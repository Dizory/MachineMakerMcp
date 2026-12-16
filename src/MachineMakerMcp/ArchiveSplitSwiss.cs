using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class ArchiveGraph
{
    private static void CompleteSplitSwiss(Unit owner, KinematicTree tree, Dictionary<string, Part> nodes, XDocument xml)
    {
        if (owner is not Swiss swiss || tree.NativeSwiss || tree.Group != "Swiss")
            throw SplitSwissError("expected an explicit independent Swiss tree");

        var authored = tree.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var state = xml.Root?.Element("SCType")?.Element("MachineStateParameters");
        Part RequireAxis(string address, string kind, int channel, string parent)
        {
            string id = "Axis" + address;
            if (!authored.TryGetValue(id, out var node) || node.Kind != kind || node.Channel != channel ||
                node.Parent != parent || node.Address != address || node.Drive != null ||
                !nodes.TryGetValue(id, out var part) || part.AxisParameters == null ||
                state?.Elements("SCType").Any(parameter =>
                    (string?)parameter.Attribute("ID") == (node.ParameterId ?? id + "Pos")) != true)
                throw SplitSwissError(id);
            return part;
        }

        swiss.Z1 = RequireAxis("Z1", "linear", 1, "Base");
        swiss.C1 = RequireAxis("C1", "rotary", 1, "AxisZ1");
        swiss.Y1 = RequireAxis("Y1", "linear", 1, "Base");
        swiss.X1 = RequireAxis("X1", "linear", 1, "AxisY1");
        swiss.X2 = RequireAxis("X2", "linear", 2, "Base");
        swiss.Z2 = RequireAxis("Z2", "linear", 2, "AxisX2");
        swiss.C2 = RequireAxis("C2", "rotary", 2, "AxisZ2");
        if (tree.Nodes.Count(node => node.IsMotion) != 9)
            throw SplitSwissError("expected nine independent axes");
        Part splitHead = RequireFrame("SplitHead", "AxisX1");
        RequireFrame("DirectHead", splitHead.Name);
        RequireFrame("ReverseHead", splitHead.Name);
        swiss.B = RequireAxis("B1", "rotary", 1, "DirectHead");
        Part b2 = RequireAxis("B2", "rotary", 2, "ReverseHead");

        var names = authored.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var y2 = FixedNode("AxisY2", 2);
        swiss.Y2 = Attach(nodes["Base"], new Part(owner, y2));
        swiss.Y2.Enabled = false;

        var main = RequireSpindle("MainSpindle", "AxisC1", 1, "LeftLatheSpindle");
        var sub = RequireSpindle("SubSpindle", "AxisC2", 2, "RightLatheSpindle");
        if (tree.Nodes.Count(node => node.Kind == "workpiece") != 2)
            throw SplitSwissError("expected two spindle holders");
        swiss.MainSpindle = AttachSeat(swiss.C1, swiss.C1, main, new SwissWorkpiece(owner, main)
        {
            HolderType = SwissHolderType.LeftLatheSpindle,
            SpindleParamID = SpindleParameter(main)
        });
        swiss.SubSpindle = AttachSeat(swiss.C2, swiss.C2, sub, new SwissTool(owner, sub)
        {
            HolderType = SwissHolderType.RightLatheSpindle,
            SpindleParamID = SpindleParameter(sub),
            XAxisId = "AxisX2",
            YAxisId = "AxisY2",
            ZAxisId = "AxisZ2"
        });

        swiss.X1TurnBlockNode = Block(swiss.X1, "ODTurnToolsBlock", 1, false);
        swiss.X1DriveBlockNode = Block(swiss.X1, "ODDriveToolsBlock", 1, false);
        swiss.BTools1BlockNode = Block(swiss.B, "MainAxialTools", 1, true);
        swiss.BTools2BlockNode = Block(b2, "SubAxialTools", 2, true);
        swiss.Y2SocketsBlockNode = Block(swiss.Y2, "CounterToolsBlock", 2, false);
        swiss.Z2SocketsBlockNode = Block(swiss.Z2, "SubSpindleTools", 2, false);

        int mainTools = 0, subTools = 0;
        foreach (var tool in tree.Nodes.Where(node => node.Kind == "tool"))
        {
            if (tool.Number <= 0) throw SplitSwissError(tool.Id);
            var holder = new SwissTool(owner, tool)
            {
                XAxisId = "AxisX1",
                YAxisId = "AxisY1",
                ZAxisId = tool.Channel == 1 ? "AxisZ1" : "AxisZ2"
            };
            switch (tool.Parent, tool.Channel)
            {
                case ("AxisB1", 1):
                    AttachSeat(swiss.B, swiss.BTools1BlockNode, tool, holder);
                    mainTools++;
                    break;
                case ("AxisB2", 2):
                    AttachSeat(b2, swiss.BTools2BlockNode, tool, holder);
                    subTools++;
                    break;
                default:
                    throw SplitSwissError(tool.Id);
            }
        }
        if (mainTools == 0 || subTools == 0)
            throw SplitSwissError("expected tool holders on both B axes");

        Part RequireFrame(string id, string parent)
        {
            if (!authored.TryGetValue(id, out var node) || node.Kind != "fixed" || node.Parent != parent ||
                !nodes.TryGetValue(id, out var part))
                throw SplitSwissError(id);
            return part;
        }

        KinematicNode RequireSpindle(string id, string axis, int channel, string holderType)
        {
            if (!authored.TryGetValue(id, out var node) || node.Kind != "workpiece" || node.Parent != axis ||
                node.SpindleAxis != axis || node.Channel != channel || node.HolderType != holderType)
                throw SplitSwissError(id);
            return node;
        }

        string SpindleParameter(KinematicNode holder)
        {
            var axis = authored[holder.SpindleAxis!];
            return axis.ParameterId ?? axis.Id + "Pos";
        }

        KinematicNode FixedNode(string id, int channel)
        {
            if (!names.Add(id)) throw SplitSwissError("reserved node ID " + id);
            return new(id, null, "fixed", [0, 0, 0], [0, 0, 1], null, 0, 0, 0, 0, "CNC", channel, 0, null);
        }

        SwissToolBlock Block(Part parent, string id, int channel, bool enabled) =>
            Attach(parent, new SwissToolBlock(owner, FixedNode(id, channel)) { Enabled = enabled });

        T AttachSeat<T>(Part source, Part parent, KinematicNode node, T holder) where T : SwissHolder
        {
            var seat = source.ConnectionPlaces.SingleOrDefault(place =>
                place.Caption == node.Id && place.ConnectorApplication != null && place.Connection == null)
                ?? throw SplitSwissError("missing holder connector " + node.Id);
            // The original socket pose includes the inverse basis of the rotary parent.
            // Any inserted block has identity pose, so move that pose to the holder exactly once.
            source.ConnectionPlaces.Remove(seat);
            holder.Location = seat.Location;
            seat.Owner = holder;
            seat.Caption = seat.ConnectorApplication!.Id;
            seat.Location = new(Identity());
            holder.ConnectionPlaces.Add(seat);
            return Attach(parent, holder);
        }

        T Attach<T>(Part parent, T child) where T : Part
        {
            var outgoing = new Socket(parent, child.Name + " Out");
            var incoming = new Socket(child, child.Name + " In");
            incoming.Connection = outgoing.Connection = new Rigid(outgoing, incoming);
            parent.ConnectionPlaces.Add(outgoing);
            child.ConnectionPlaces.Add(incoming);
            owner.Nodes.Add(child);
            return child;
        }
    }

    private static McpException SplitSwissError(string reason) => new("MMM_SPLIT_SWISS_GRAPH: " + reason);
}
