using System.Runtime.Serialization;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MachineMakerMcp;

internal static partial class ArchiveGraph
{
    // The Swiss inspector binds by position to nine joint presenters. Extra
    // parts also change the visual count and prevent Apply from completing.
    // This page transports limits only, never the pose or parent of B2.
    internal static readonly string[] LimitAddresses = ["Z1","C1","Y1","X1","B1","B2","X2","Z2","C2"];

    internal static XElement SwissLimitGraph(KinematicTree tree, string guid)
    {
        var axes = tree.Nodes.Where(n => n.Address != null).ToDictionary(n => n.Address!);
        if (axes.Count != LimitAddresses.Length || LimitAddresses.Any(a => !axes.ContainsKey(a)))
            throw SplitSwissError("limits require nine independent axes");
        var owner = new Swiss { GUID = guid, Caption = "Swiss B1 B2 Limits", AxialToolsThickness = 10 };
        var body = new Part(owner, tree.Nodes.Single(n => n.Kind == "base"));
        owner.Nodes.Add(body);
        body.ConnectionPlaces.Add(owner.IncomingBaseConnectionPlace = new Socket(body, "Base"));
        Part Add(Part parent, string address)
        {
            var n = axes[address];
            var part = new Part(owner,n) { AxisParameters = new(n, owner.Nodes.Count) };
            var input = new Socket(part,n.Id + " In");
            var output = new Socket(parent,n.Id + " Out");
            parent.ConnectionPlaces.Add(output);
            part.ConnectionPlaces.Add(input);
            input.Connection = output.Connection = n.Kind == "rotary"
                ? new Turn(output,input,n) : new Slide(output,input,n);
            owner.Nodes.Add(part);
            owner.JointsDirections.Add(part,new(n.Direction));
            return part;
        }
        owner.Z1 = Add(body,"Z1");
        owner.C1 = Add(owner.Z1,"C1");
        owner.Y1 = Add(body,"Y1");
        owner.X1 = Add(owner.Y1,"X1");
        owner.B = Add(owner.X1,"B1");
        owner.Y2 = Add(body,"B2");
        owner.X2 = Add(body,"X2");
        owner.Z2 = Add(owner.X2,"Z2");
        owner.C2 = Add(owner.Z2,"C2");
        T Attach<T>(Part parent,T part) where T:Part
        {
            var output = new Socket(parent,part.Name+" Out");
            var input = new Socket(part,part.Name+" In");
            output.Connection = input.Connection = new Rigid(output,input);
            part.ConnectionPlaces.Add(input);
            parent.ConnectionPlaces.Add(output);
            return part;
        }
        SwissToolBlock Block(Part parent,string id,int channel) =>
            Attach(parent,new SwissToolBlock(owner, new(id,null,"fixed",[0,0,0],[0,0,1],null,0,0,0,0,"CNC",channel,0,null))
            { Enabled = false });
        owner.MainSpindle = Attach(owner.C1, new SwissWorkpiece(owner,tree.Nodes.Single(n => n.Id == "MainSpindle"))
            { HolderType = SwissHolderType.LeftLatheSpindle, SpindleParamID = "AxisC1Pos" });
        owner.SubSpindle = Attach(owner.C2, new SwissTool(owner,tree.Nodes.Single(n => n.Id == "SubSpindle"))
            { HolderType = SwissHolderType.RightLatheSpindle, SpindleParamID = "AxisC2Pos",
              XAxisId = "AxisX2", YAxisId = "AxisY2", ZAxisId = "AxisZ2" });
        foreach (var holder in new SwissHolder[] { owner.MainSpindle,owner.SubSpindle })
            holder.ConnectionPlaces.Add(new Socket(holder,"TWorkpieceHolderNode")
                { ConnectorApplication = new("TWorkpieceHolderNode",[]) });
        owner.X1TurnBlockNode = Block(owner.X1,"ODTurnToolsBlock",1);
        owner.X1DriveBlockNode = Block(owner.X1,"ODDriveToolsBlock",1);
        owner.BTools1BlockNode = Block(owner.B,"MainAxialTools",1);
        owner.BTools2BlockNode = Block(owner.B,"SubAxialTools",2);
        owner.Y2SocketsBlockNode = Block(owner.Y2,"CounterToolsBlock",2);
        owner.Z2SocketsBlockNode = Block(owner.Z2,"SubSpindleTools",2);
        using var buffer = new MemoryStream();
        new DataContractSerializer(typeof(Unit), AdditionalRobotTypes()).WriteObject(buffer,owner);
        buffer.Position = 0;
        return XElement.Load(buffer);
    }
}

internal sealed partial class AssemblyArchive
{
    internal KinematicTree LimitSource(string sha, int index, Guid expected)
    {
        var source = SourceFor(sha, index, out _);
        if (mechanism || !source.SplitSwissGraph || expected == Guid.Empty)
            throw Error("SWISS_EDITOR_SOURCE");
        var owner = Resolve(Child(xml.Root, "Mechanisms")!.Elements().ElementAt(index), Objects(xml.Root!));
        if (Guid.Parse(RequiredGuid(Child(owner, "GUID"))) != expected) throw Error("SWISS_EDITOR_IDENTITY");
        var tree = source.PreviewTree();
        if (ArchiveGraph.IsManualSplitSwiss(tree)) throw Error("SWISS_EDITOR_SOURCE");
        return tree;
    }

    private object? WriteSwissLimitsPage(ArchiveSource source, CancellationToken token)
    {
        var tree = source.PreviewTree();
        if (ArchiveGraph.IsManualSplitSwiss(tree)) return null;
        var owner = Resolve(Child(xml.Root, "Mechanisms")!.Elements().Single(), Objects(xml.Root!));
        var guid = RequiredGuid(Child(owner, "GUID"));
        var graph = ArchiveGraph.SwissLimitGraph(tree,guid);
        var page = NewAssembly("Swiss B1 B2 Limits", "SwissTypeMachineBuilding", [graph]);
        var result = JsonNode.Parse(WriteNew(new(page, [], []), false, token))!;
        return new { path = (string)result["path"]!, sha256 = (string)result["sha256"]!,
            mechanismGuid = guid, scope = "limitsOnly", addresses = ArchiveGraph.LimitAddresses,
            editorSlots = new Dictionary<string,string> { ["B"] = "B1", ["Y2"] = "B2" },
            motionModel = false, mergeTool = "merge_archive_axis_edits" };
    }
}

public static partial class OsdTools
{
    private static JsonObject SwissLimitChanges(AssemblyArchive original, string sha, int index,
        XElement page, string[] addresses)
    {
        var schema = EditorTransferChild(page, "Schema", required: true)!;
        if (EditorTransferValue(schema, "MechanismType") != "SwissType2FBMachine" ||
            !Guid.TryParse(EditorTransferValue(schema, "MechanismGuid"), out var guid))
            throw EditorTransferError("SWISS_IDENTITY");
        var source = original.LimitSource(sha, index, guid);
        var axes = source.Nodes.Where(n => n.Address != null).ToDictionary(n => n.Address!);
        var state = EditorTransferChild(page, "MachineStateParameters", required: true)!;
        var dimensions = EditorTransferChild(page, "MachineDimensions", required: true)!;
        if (EditorTransferValue(dimensions,"Y2Axis") != "True" ||
            EditorTransferValue(EditorTransferChild(dimensions,"BAxis",true)!, "Enabled") != "True" ||
            axes.ContainsKey("Y2")) throw EditorTransferError("SWISS_INACTIVE_LIMIT");
        var changes = new JsonObject();
        foreach (var address in addresses)
        {
            if (!axes.TryGetValue(address, out var axis)) throw EditorTransferError("SWISS_AXIS: " + address);
            string slot = address switch { "B1" => "B", "B2" => "Y2", _ => address };
            var row = EditorTransferChild(state, "Axis" + slot + "Pos", required:true)!;
            if (EditorTransferValue(row,"Enabled") is { } enabled && !string.Equals(enabled,"True",StringComparison.OrdinalIgnoreCase))
                throw EditorTransferError("SWISS_INACTIVE_LIMIT");
            double Read(string key) => (double)EditorTransferScalar(EditorTransferValue(row, key)
                ?? throw EditorTransferError("SWISS_LIMIT: " + key), "number", key);
            var min = Read("Min");
            var max = Read("Max");
            if (min > max || axis.Home < min || axis.Home > max) throw EditorTransferError("SWISS_RANGE: " + address);
            var delta = new JsonObject();
            if ((float)axis.Min != (float)min) delta["min"] = min;
            if ((float)axis.Max != (float)max) delta["max"] = max;
            if (delta.Count != 0) changes[address] = delta;
        }
        return changes;
    }
}
