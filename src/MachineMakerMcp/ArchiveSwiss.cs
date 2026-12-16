using System.Globalization;
using System.Runtime.Serialization;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class ArchiveGraph
{
    private const string SwissNodes = Model + ".MachineNodeType";

    [DataContract(Name = "SwissTypeMachine", Namespace = Mechanisms, IsReference = true)]
    private abstract class SwissMachine : Unit;

    [DataContract(Name = "SwissType2FBMachine", Namespace = Mechanisms, IsReference = true)]
    private sealed class Swiss : SwissMachine
    {
        [DataMember] public Part Z1 = null!;
        [DataMember] public Part C1 = null!;
        [DataMember] public Part Y1 = null!;
        [DataMember] public Part X1 = null!;
        [DataMember] public Part B = null!;
        [DataMember] public Part Y2 = null!;
        [DataMember] public Part X2 = null!;
        [DataMember] public Part Z2 = null!;
        [DataMember] public Part C2 = null!;
        [DataMember] public SwissWorkpiece MainSpindle = null!;
        [DataMember] public SwissTool SubSpindle = null!;
        [DataMember] public SwissToolBlock X1TurnBlockNode = null!;
        [DataMember] public SwissToolBlock X1DriveBlockNode = null!;
        [DataMember] public SwissToolBlock BTools1BlockNode = null!;
        [DataMember] public SwissToolBlock BTools2BlockNode = null!;
        [DataMember] public SwissToolBlock Y2SocketsBlockNode = null!;
        [DataMember] public SwissToolBlock Z2SocketsBlockNode = null!;
        [DataMember] public double AxialToolsThickness;
    }

    [DataContract(Name = "ToolsBlockNode", Namespace = SwissNodes, IsReference = true)]
    private sealed class SwissToolBlock(Unit owner, KinematicNode node) : Part(owner, node);

    [DataContract(Name = "SocketNode", Namespace = SwissNodes, IsReference = true)]
    private sealed class SwissSocket(Unit owner, KinematicNode node, int number) : Part(owner, node)
    {
        [DataMember] public int N = number;
    }

    [DataContract(Name = "ToolWorkpieceSocket.SocketHolderType", Namespace = SwissNodes)]
    private enum SwissHolderType
    {
        [EnumMember] Unknown,
        [EnumMember] LeftLatheSpindle,
        [EnumMember] RightLatheSpindle
    }

    [DataContract(Name = "ToolWorkpieceSocket", Namespace = SwissNodes, IsReference = true)]
    private abstract class SwissHolder(Unit owner, KinematicNode node) : Part(owner, node)
    {
        [DataMember] public SwissHolderType HolderType;
        [DataMember] public bool InverseRotationDirection = node.InverseRotation ?? true;
        [DataMember] public string DefaultClampID = (node.DefaultClampId ?? 1).ToString(CultureInfo.InvariantCulture);
        [DataMember] public string SpindleParamID = "";
        [DataMember] public string Channel = node.Channel.ToString(CultureInfo.InvariantCulture);
    }

    [DataContract(Name = "WorkpieceHolderNode", Namespace = SwissNodes, IsReference = true)]
    private sealed class SwissWorkpiece(Unit owner, KinematicNode node) : SwissHolder(owner, node);

    [DataContract(Name = "ToolHolderNode", Namespace = SwissNodes, IsReference = true)]
    private sealed class SwissTool(Unit owner, KinematicNode node) : SwissHolder(owner, node)
    {
        [DataMember] public int N = node.Number > 0 ? node.Number : -1;
        [DataMember] public int ToolNumber = -1;
        [DataMember] public string XAxisId = "AxisX";
        [DataMember] public string YAxisId = "AxisY";
        [DataMember] public string ZAxisId = "AxisZ";
    }

    private static Unit NewSwiss(KinematicTree tree)
    {
        if (!tree.NativeSwiss)
            throw new McpException("MMM_SWISS_PROFILE: use the parametric Swiss definition");
        return new Swiss();
    }

    private static Part NewSwissPart(Unit owner, KinematicNode node) => new(owner, node);

    private static double[] SwissSlotOrigin(XElement slot, string group, bool subAxial)
    {
        double Read(string coordinate) => (double)slot.Element(coordinate)!.Attribute("DefaultValue")!;
        double x = Read("X"), y = Read("Y"), z = Read("Z");
        return group switch
        {
            "LatheTools" or "ODDriveTools" => [-y, -z, x],
            "AxialTools" when subAxial => [-x, -y, z],
            "AxialTools" => [-y, -x, -z],
            "SubTools" => [-x, y, -z],
            _ => [x, y, z]
        };
    }

    private static void CompleteSwiss(Unit owner, KinematicTree tree, Dictionary<string, Part> nodes, XDocument xml, bool subAxial)
    {
        var swiss = (Swiss)owner;
        var dimensions = xml.Root!.Element("SCType")!.Element("MachineDimensions")!;
        var axes = tree.Nodes.Where(node => node.IsMotion).ToDictionary(node => node.Id, StringComparer.Ordinal);
        var state = xml.Root!.Element("SCType")!.Element("MachineStateParameters")!;
        foreach (var axis in axes.Values)
        {
            var part = nodes[axis.Id];
            var parameters = part.AxisParameters!;
            var declaration = state.Element(axis.Id + "Pos")!;
            parameters.Channel = axis.Channel + 1;
            parameters.HasBrake = (bool?)declaration.Element("HasBrake")?.Attribute("DefaultValue") ?? false;
            parameters.Increment = (double?)declaration.Element("Incr")?.Attribute("DefaultValue") ?? .001;
            // Keep the physical roles by XML ID. In JSL the names and addresses
            // of the two main slides exchange while their children stay put.
            if (axis.Address != axis.Id[4..]) part.Name = axis.Address!;
        }
        var axisByAddress = axes.Values.ToDictionary(axis => axis.Address!, StringComparer.Ordinal);
        swiss.Z1 = nodes["AxisZ1"];
        swiss.C1 = nodes["AxisC1"];
        swiss.Y1 = nodes["AxisY1"];
        swiss.X1 = nodes["AxisX1"];
        swiss.X2 = nodes["AxisX2"];
        swiss.Z2 = nodes["AxisZ2"];
        swiss.C2 = nodes["AxisC2"];
        swiss.B = GetOrCreateFixedAxis("AxisB", swiss.X1);
        swiss.Y2 = GetOrCreateFixedAxis("AxisY2", nodes["Schema"]);

        swiss.MainSpindle = Attach(swiss.C1, new SwissWorkpiece(owner, Holder("MainSpindle", 1))
        {
            HolderType = SwissHolderType.LeftLatheSpindle,
            SpindleParamID = "AxisC1Pos"
        });
        swiss.SubSpindle = Attach(swiss.C2, new SwissTool(owner, Holder("SubSpindle", 2))
        {
            HolderType = SwissHolderType.RightLatheSpindle,
            SpindleParamID = "AxisC2Pos",
            XAxisId = "AxisX2",
            YAxisId = "AxisY2",
            ZAxisId = "AxisZ2"
        });
        AddApplication(swiss.MainSpindle, "TWorkpieceHolderNode", []);
        AddApplication(swiss.SubSpindle, "TWorkpieceHolderNode", []);

        swiss.X1TurnBlockNode = ToolBlock(swiss.X1, "LatheTools", "ODTurnToolsBlock", 1, false);
        swiss.X1DriveBlockNode = ToolBlock(swiss.X1, "ODDriveTools", "ODDriveToolsBlock", 1, true);
        // AxialTools holds one set of seats. Thickness offsets the editor's
        // paired preview, so it remains metadata on the Swiss mechanism.
        swiss.BTools1BlockNode = subAxial
            ? EmptyAxialBlock("MainAxialTools", 1)
            : ToolBlock(swiss.B, "AxialTools", "MainAxialTools", 1, false);
        swiss.BTools2BlockNode = subAxial
            ? ToolBlock(swiss.B, "AxialTools", "SubAxialTools", 2, false)
            : EmptyAxialBlock("SubAxialTools", 2);
        swiss.Y2SocketsBlockNode = ToolBlock(swiss.Y2, "CounterTools", "CounterToolsBlock", 2, true);
        swiss.Z2SocketsBlockNode = ToolBlock(swiss.Z2, "SubTools", "SubSpindleTools", 2, true);
        swiss.AxialToolsThickness = (double)dimensions.Element("AxialTools")!.Element("Thickness")!.Attribute("DefaultValue")!;

        Part GetOrCreateFixedAxis(string id, Part parent) =>
            nodes.TryGetValue(id, out var axis) ? axis : Attach(parent, new Part(owner, Holder(id, 0)));

        SwissToolBlock EmptyAxialBlock(string id, int channel) =>
            Attach(swiss.B, new SwissToolBlock(owner, Holder(id, channel)) { Enabled = false });

        SwissToolBlock ToolBlock(Part parent, string group, string id, int channel, bool socket)
        {
            var slots = dimensions.Element(group)!.Elements().Where(slot =>
                (string?)slot.Element("Enabled")?.Attribute("DefaultValue") == "True").ToArray();
            if ((group == "AxialTools" && !axes.ContainsKey("AxisB") ||
                 group == "CounterTools" && !axes.ContainsKey("AxisY2")) && slots.Length != 0)
                throw new McpException($"MMM_SWISS_TOOLS: {group} requires its authored axis");

            bool reverseAxial = group == "AxialTools" && subAxial;
            var block = Attach(parent, new SwissToolBlock(owner, Holder(id, channel)) { Enabled = slots.Length != 0 });
            foreach (var slot in slots)
            {
                double[] origin = SwissSlotOrigin(slot, group, subAxial);
                int number = (int)slot.Element("N")!.Attribute("DefaultValue")!;
                var node = Holder(group + slot.Name.LocalName, channel) with { Origin = origin, Number = number };
                if (socket)
                    Attach(block, new SwissSocket(owner, node, number));
                else
                {
                    var tool = Attach(block, new SwissTool(owner, node)
                    {
                        XAxisId = axisByAddress["X1"].Id,
                        YAxisId = axisByAddress["Y1"].Id,
                        ZAxisId = axisByAddress[reverseAxial ? "Z2" : "Z1"].Id
                    });
                    if (group == "LatheTools")
                        AddApplication(tool, "TLatheCutterHolder", [Use.LatheCutter]);
                    else
                        AddApplication(tool, "TMillToolHolder", [Use.MillTool]);
                }
            }
            return block;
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

        static void AddApplication(Part part, string id, Use[] uses) =>
            part.ConnectionPlaces.Add(new Socket(part, id) { ConnectorApplication = new(id, uses) });

        static KinematicNode Holder(string id, int channel) =>
            new(id, null, "fixed", [0, 0, 0], [0, 0, 1], null, 0, 0, 0, 0, "CNC", channel, 0, null);
    }
}
