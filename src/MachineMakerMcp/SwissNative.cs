using System.Collections;
using System.Text.Json.Serialization;
using System.Xml;
using static MachineMakerMcp.MachineCoreHost;

namespace MachineMakerMcp;

internal static class SwissNative
{
    private const string TemplateName = "Type A (X2 - Y)";

    internal sealed record Holder(int Number, string Axis, string Block, string NodeType, string Connection, bool Enabled);

    internal sealed record HolderReadback(int SocketNodeCount, int ToolBlockCount, Holder X1Turn, Holder BTools1)
    {
        // GetSocketNodes lists a different node type. Only the block children identify the holders.
        internal bool IsValid() => SocketNodeCount >= 0 && ToolBlockCount == 6 &&
            X1Turn == new Holder(7, "X1", "X1TurnBlockNode", "ToolHolderNode", "Fixed", true) &&
            BTools1 == new Holder(11, "B", "BTools1BlockNode", "ToolHolderNode", "Fixed", true);
    }

    internal sealed record ReadBack(string EditorVersion, bool TurnBlockEnabled, bool AxialBlockEnabled,
        HolderReadback HolderReadback, SwissChains? KinematicChains,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        double[]? X1ToBaseAtReadback = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? HomeCoreSha256 = null);

    internal static async Task<ReadBack> Save(string folder, string id, string guid, double initial,
        double design, double[] centerInX1Mm, double thicknessMm, SwissTools.ManualB expected, bool includeChains,
        bool includeSpindles, string[] nodeRoles, bool readY2, SwissLinearLimits? linearLimits,
        string[]? chStems = null, SwissToolChange? toolChange = null)
    {
        if (!SwissWorker.SupportedAngles(initial, design))
            throw new InvalidDataException(SwissWorker.PrecisionError);
        if (!SwissWorker.SupportedDimensions(centerInX1Mm, thicknessMm))
            throw new InvalidDataException(SwissWorker.DimensionPrecisionError);
        if (!SwissWorker.SupportedHolders(expected.Holders))
            throw new InvalidDataException(SwissWorker.HolderPrecisionError);

        var host = new MachineCoreHost(CamPath());
        string editorVersion = host.EditorVersion ?? throw new InvalidDataException(EditorBuild.Error);
        host.Register("ILogger");
        host.Register("ICAMUtilsProvider");
        host.Register("IGuidGenerator");
        host.Register("ILocalizationProvider");
        dynamic assembly = host.Assembly = host.New("Assembly.Assembly");
        dynamic load = host.Load = host.New("Assembly.AssemblyDeserializationSession");
        host.Register("IAssemblyProvider");

        dynamic machine = host.New("Mechanisms.SwissType2FBMachine");
        machine.ProcessInitNodesAddressables(assembly.Mechanisms);
        var variants = ((IEnumerable)machine.GetTemplateTypes()).Cast<dynamic>()
            .Where(item => (string)item.Item2 == TemplateName).ToArray();
        if (variants.Length != 1 || !(bool)machine.ChangeKinematicsByTemplateType(variants[0].Item1))
            throw new InvalidDataException("SWISS_TEMPLATE_LOAD_FAILED");

        dynamic save = host.Save = host.New("Assembly.AssemblySerializationSession");
        host.Mechanism = machine;
        object presenter = host.Proxy("IMechanismPresenter");
        var reader = host.Core(Scheme + "MachineSchemeDeserializer");
        var writer = host.Core(Scheme + "MachineSchemeSerializer");
        var swissData = host.Core(Scheme + "MachineSchemeData.SwissTypeMachineData");
        var ext = host.Core(Model + "MachineScheme.SCTypeExtensions");

        machine.AxialToolsThickness = thicknessMm;
        save.Start();
        save.SetSchemeMainFolder(folder);
        dynamic collection = Call(reader, "LoadInheritedFromSwissType2FBMachine", id);
        save.SetMachineCollection(collection);
        collection.Caption = id;
        Call(ext, "SetValueToFoundChildId", (object)collection, "GUID", guid);
        Call(ext, "SetValueToFoundChildId", (object)collection, "Name", id);
        dynamic schema = GetSchema(ext, (object)collection);
        Call(ext, "MakeObjectByType", (object)schema, (object)collection.XMLObjectType, null, null);
        schema.Parent = collection;

        var roleType = host.Core(Model + "Mechanisms.SwissTypeMachine+STM_NodeType");
        linearLimits?.Apply(LinearNodes((object)machine, roleType));
        dynamic bRole = Enum.Parse(roleType, "B");
        dynamic x1Role = Enum.Parse(roleType, "X1");
        dynamic axis = machine.GetNodeByNodeType(bRole);
        dynamic parameters = axis.AxisParameters;
        var controlType = ((object)parameters).GetType().GetProperty("Control")!.PropertyType;
        parameters.Control = (dynamic)Enum.Parse(controlType, "Manual");
        var vector = host.Math.GetType("MachineCore.Mathematics.Vector3D", true)!;
        SetPosition((object)axis.Location, vector, centerInX1Mm[0], centerInX1Mm[1], centerInX1Mm[2]);
        dynamic joint = axis.GetIncomingMovableConnection();
        joint.Min = 0f;
        joint.Max = 90f;
        joint.Home = (float)initial;
        joint.DesignTimeValue = (float)design;

        var holderType = host.Core(Model + "MachineNodeType.ToolHolderNode");
        dynamic fixedConnection = Enum.Parse(host.Core(Model + "MachineNode+ConnectionType"), "Fixed");
        void AddHolder(dynamic block, int number, double[] position)
        {
            block.Enabled = true;
            dynamic holder = Activator.CreateInstance(holderType, (object)machine)!;
            holder.Name = $"Test{number}";
            holder.N = number;
            holder.ConnectToNode(block, fixedConnection);
            SetPosition((object)holder.Location, vector, position[0], position[1], position[2]);
        }
        AddHolder(machine.X1TurnBlockNode, 7, expected.Holders.Lathe7);
        AddHolder(machine.BTools1BlockNode, 11, expected.Holders.Axial11);

        var osdReader = host.Core(Model + "OSD.OSDReader");
        void AssignImage(dynamic node, string image)
        {
            string path = Path.Combine(folder, "Images", image);
            object matrix = Call(osdReader, "GetMatrixFromOSD", path);
            dynamic visual = node.VisualModel;
            visual.FileName = path;
            object location = visual.Location;
            location.GetType().GetMethod("SetMatrixD")!.Invoke(location, [matrix]);
        }
        AssignImage(machine.GetNodeByNodeType(x1Role), "AxisX1.osd");
        AssignImage(axis, "AxisB.osd");
        if (includeSpindles)
        {
            AssignImage(machine.C1, "AxisC1.osd");
            AssignImage(machine.C2, "AxisC2.osd");
        }
        foreach (var role in nodeRoles)
        {
            dynamic kind = Enum.Parse(roleType, role);
            dynamic node = role == "Base" ? machine.BaseNode : machine.GetNodeByNodeType(kind);
            AssignImage(node, SwissImageNodes.Stem(role) + ".osd");
        }

        Call(swissData, "SaveSwiss2FBMachine", (object)schema, presenter);
        // Declare the links before MachineCore computes SchemeContentHash. The child sees
        // only controlled stand-ins. The parent generates hulls from the actual placed files.
        foreach (string stem in chStems ?? [])
        {
            object current = schema;
            foreach (string part in SwissHulls.NodePath(stem).Split('/', StringSplitOptions.RemoveEmptyEntries))
                current = Child(ext, current, part, "GetChildByType") ?? Child(ext, current, part, "GetChildById")
                    ?? throw new InvalidDataException("SWISS_CH_BINDING");
            dynamic image = Child(ext, current, "ImageFile", "GetChildByType")
                ?? throw new InvalidDataException("SWISS_CH_BINDING");
            if ((string)image.DefaultValue != $@"Images\{stem}.osd")
                throw new InvalidDataException("SWISS_CH_BINDING");
            dynamic attribute = Enum.Parse(host.Core(Model + "MachineScheme.SCTypeAttribute"), "CHFileName");
            image.SetAttributeValue(attribute, $@"Images\{stem}.ch");
        }
        Call(host.Core(Scheme + "MachineSchemeData.MachineMakerData"), "SetMachineMakerData",
            (object)collection, editorVersion, false);
        if (toolChange != null)
            Call(ext, "SetValueToFoundChildId", (object)collection, "ToolChangeMachineState", toolChange.State);
        string xml = Path.Combine(folder, id + ".xml");
        if (!(bool)Call(writer, "SaveToPath", (object)save.GetResultSCCollection(), xml))
            throw new InvalidDataException("SWISS_SAVE_FAILED");
        var doc = new XmlDocument { XmlResolver = null };
        doc.Load(xml);
        if (!(bool)Call(writer, "CheckSchemeContentHash", doc))
            throw new InvalidDataException("SWISS_CONTENT_HASH_MISMATCH");

        load.Start();
        load.SetSCCollectionItems(Call(reader, "LoadSCCollectionItemsFromPath", xml, true), xml);
        dynamic task = Call(swissData, "LoadSwissTypeMachineFromXML", (object)load);
        await (Task)task;
        if (task.Result.Count != 1)
            throw new InvalidDataException("SWISS_MACHINE_COUNT");

        object restoredCollection = load.MachineCollectionItem;
        if (Child(ext, restoredCollection, "GUID", "GetChildByType")?.DefaultValue != guid ||
            Child(ext, restoredCollection, "Name", "GetChildByType")?.DefaultValue != id)
            throw new InvalidDataException("SWISS_IDENTITY_MISMATCH");
        object? tag = Child(ext, restoredCollection, EditorBuild.Node, "GetChildById");
        object flag = Enum.Parse(host.Core(Model + "MachineScheme.SCTypeAttribute"), EditorBuild.NightFlag);
        if (tag == null || ((dynamic)tag).DefaultValue != editorVersion ||
            !(bool)Call(ext, "HasAttribute", tag, flag) ||
            (string)Call(ext, "GetAttributeValue", tag, flag) != "False")
            throw new InvalidDataException(EditorBuild.Error);

        dynamic restored = task.Result[0];
        CheckTree((object)machine, (object)restored);
        linearLimits?.Verify(LinearNodes((object)restored, roleType));
        if (includeSpindles &&
            (!ReferenceEquals((object)restored.MainSpindle.GetParent(), (object)restored.C1) ||
             !ReferenceEquals((object)restored.SubSpindle.GetParent(), (object)restored.C2) ||
             restored.MainSpindle.GetIncomingConnectionType().ToString() != "Fixed" ||
             restored.SubSpindle.GetIncomingConnectionType().ToString() != "Fixed"))
            throw new InvalidDataException("SWISS_TREE_READBACK_FAILED");
        dynamic b = restored.GetNodeByNodeType(bRole);
        dynamic x1 = restored.GetNodeByNodeType(x1Role);
        dynamic restoredJoint = b.GetIncomingMovableConnection() ?? throw new InvalidDataException("SWISS_AXIS_READBACK_FAILED");
        if ((string)b.AxisParameters.Address != "B" || (string)x1.AxisParameters.Address != "X1" ||
            !ReferenceEquals((object)b.GetParent(), (object)x1) ||
            b.AxisParameters.Control.ToString() != "Manual" ||
            restoredJoint.Min != 0 || restoredJoint.Max != 90 ||
            restoredJoint.Home != initial || restoredJoint.DesignTimeValue != design ||
            !AtPosition((object)b, centerInX1Mm[0], centerInX1Mm[1], centerInX1Mm[2]))
            throw new InvalidDataException("SWISS_AXIS_READBACK_FAILED");

        if (restored.AxialToolsThickness != thicknessMm ||
            ((IEnumerable)restored.BTools2BlockNode.GetChilds()).Cast<object>().Any())
            throw new InvalidDataException("SWISS_HOLDER_READBACK_FAILED");
        var blocks = ((IEnumerable)restored.GetToolsBlockNodes()).Cast<object>().ToArray();
        (object Node, Holder Report) CheckHolder(dynamic block, object parent, string name, double[] position)
        {
            var holders = ((IEnumerable)block.GetChilds()).Cast<object>().ToArray();
            if (blocks.Count(item => ReferenceEquals(item, (object)block)) != 1 ||
                !ReferenceEquals((object)block.GetParent(), parent) ||
                holders.Length != 1 || holders[0].GetType() != holderType ||
                !ReferenceEquals((object)((dynamic)holders[0]).GetParent(), (object)block) ||
                !AtPosition(holders[0], position[0], position[1], position[2]))
                throw new InvalidDataException("SWISS_HOLDER_READBACK_FAILED");
            dynamic child = holders[0];
            return (holders[0], new Holder((int)child.N, (string)((dynamic)parent).AxisParameters.Address,
                name, holderType.Name, (string)child.GetIncomingConnectionType().ToString(), (bool)child.Enabled));
        }
        var turn = CheckHolder((object)restored.X1TurnBlockNode, (object)x1, "X1TurnBlockNode", expected.Holders.Lathe7);
        var axial = CheckHolder((object)restored.BTools1BlockNode, (object)b, "BTools1BlockNode", expected.Holders.Axial11);
        var report = new HolderReadback((int)restored.GetSocketNodes().Count, blocks.Length, turn.Report, axial.Report);
        if (!report.IsValid()) throw new InvalidDataException("SWISS_HOLDER_READBACK_FAILED");
        // Check the restored frames in X1 independently of the visual model matrices.
        var frames = new SwissRelativeFrame(node => restored.GetNodeRealWorldD((dynamic)node, null));
        void CheckFrame(object node, double[] wanted)
        {
            var actual = frames.RelativeTo((object)x1, node);
            for (int i = 0; i < 12; i++)
                if (!(Math.Abs(actual[i] - wanted[i]) <= 1e-8))
                    throw new InvalidDataException("SWISS_FRAME_MISMATCH");
        }
        CheckFrame((object)b, expected.AxisB);
        CheckFrame(turn.Node, expected.Lathe7);
        CheckFrame(axial.Node, expected.Axial11);
        // The block flags after loading are distinct from the Tool1.Enabled fields in XML.
        object? y2 = readY2 ? restored.GetNodeByNodeType((dynamic)Enum.Parse(roleType, "Y2")) : null;
        var chains = includeChains ? SwissChains.Read((object)restored, turn.Node, axial.Node, y2, frames) : null;
        var x1ToBase = includeChains ? frames.RelativeTo((object)restored.BaseNode, (object)x1) : null;
        var homeCore = chains == null ? null :
            SwissHomeFrame.Confirm(host, (object)restored, (object)x1, chains, frames);
        return new ReadBack(editorVersion, restored.X1TurnBlockNode.Enabled, restored.BTools1BlockNode.Enabled,
            report, chains, x1ToBase, homeCore);
    }

    internal static Func<string, object?> LinearNodes(object mechanism, Type roleType) =>
        role => ((dynamic)mechanism).GetNodeByNodeType((dynamic)Enum.Parse(roleType, role));

    private static void SetPosition(object location, Type vector, double x, double y, double z)
    {
        object position = Activator.CreateInstance(vector, x, y, z)!;
        location.GetType().GetMethod("SetPosition", [vector.MakeByRefType()])!.Invoke(location, [position]);
    }

    private static void CheckTree(dynamic source, dynamic restored)
    {
        if (source.Nodes.Count != restored.Nodes.Count)
            throw new InvalidDataException("SWISS_TREE_READBACK_FAILED");
        foreach (dynamic node in source.Nodes)
        {
            dynamic copy = restored.GetNodeByNodeType(source.GetNodeTypeByNode(node))
                ?? throw new InvalidDataException("SWISS_TREE_READBACK_FAILED");
            if (node.AxisParameters?.Address != copy.AxisParameters?.Address ||
                node.GetIncomingConnectionType() != copy.GetIncomingConnectionType())
                throw new InvalidDataException("SWISS_TREE_READBACK_FAILED");
            string? sourceImage = node.VisualModel.FileName;
            string? restoredImage = copy.VisualModel.FileName;
            if ((sourceImage ?? "") != (restoredImage ?? ""))
                throw new InvalidDataException("SWISS_TREE_READBACK_FAILED");
            dynamic parent = node.GetParent();
            dynamic restoredParent = copy.GetParent();
            if ((parent is null) != (restoredParent is null) ||
                parent?.AxisParameters?.Address != restoredParent?.AxisParameters?.Address)
                throw new InvalidDataException("SWISS_TREE_READBACK_FAILED");
            if (node.GetIncomingConnectionType().ToString() == "Linear")
            {
                dynamic direction = node.GetIncomingMovableConnection().DirectionD;
                dynamic restoredDirection = copy.GetIncomingMovableConnection().DirectionD;
                if (direction.X != restoredDirection.X || direction.Y != restoredDirection.Y ||
                    direction.Z != restoredDirection.Z)
                    throw new InvalidDataException("SWISS_TREE_READBACK_FAILED");
            }
        }
    }

    private static bool AtPosition(dynamic node, double x, double y, double z)
    {
        dynamic position = node.Location.Value.Position;
        return position.X == x && position.Y == y && position.Z == z;
    }
}
