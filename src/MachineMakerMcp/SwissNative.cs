using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using static MachineMakerMcp.KinematicSettings;

namespace MachineMakerMcp;

// Built-in Type A writer. The type and its inherited CNC behavior are represented
// by the same declarations as KinematicSwiss. The saved XML is the readback input.
internal static class SwissNative
{
    internal const string BuiltIn = "built-in";
    private static readonly string[] LinearRoles = ["X1", "Y1", "Z1", "X2", "Y2", "Z2"];

    internal sealed record Holder(int Number, string Axis, string Block, string NodeType, string Connection, bool Enabled);

    internal sealed record HolderReadback(int SocketNodeCount, int ToolBlockCount, Holder X1Turn, Holder BTools1)
    {
        internal bool IsValid() => SocketNodeCount >= 0 && ToolBlockCount == 6 &&
            X1Turn == new Holder(7, "X1", "X1TurnBlockNode", "ToolHolderNode", "Fixed", true) &&
            BTools1 == new Holder(11, "B", "BTools1BlockNode", "ToolHolderNode", "Fixed", true);
    }

    internal sealed record ReadBack(string? EditorVersion, bool TurnBlockEnabled, bool AxialBlockEnabled,
        HolderReadback HolderReadback, SwissChains? KinematicChains,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        double[]? X1ToBaseAtReadback = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? HomeCoreSha256 = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? Source = null);

    internal static async Task<ReadBack> Save(string folder, string id, string guid, SwissWorker.Plan plan,
        bool includeChains)
    {
        if (!SwissWorker.SupportedAngles(plan.Initial, plan.Design))
            throw new InvalidDataException(SwissWorker.PrecisionError);
        if (!SwissWorker.SupportedDimensions(plan.Center, plan.Thickness))
            throw new InvalidDataException(SwissWorker.DimensionPrecisionError);
        if (!SwissWorker.SupportedHolders(plan.Setup.Holders))
            throw new InvalidDataException(SwissWorker.HolderPrecisionError);
        var (doc, axes) = Build(id, Guid.ParseExact(guid, "B"), plan);
        string path = Path.Combine(folder, id + ".xml");
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            doc.Save(file);
        var restored = OsdTools.LoadDraftXml(await File.ReadAllBytesAsync(path));
        return Read(restored, id, guid, axes, plan, includeChains);
    }

    internal static (XDocument Doc, KinematicTree Axes) Build(string id, Guid guid, SwissWorker.Plan source)
    {
        var axes = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (string role in LinearRoles)
        {
            var range = source.LinearLimits?.OrDefault(role, 0, 1000) ?? (Min: 0d, Max: 1000d);
            axes.Add(role, new { min = range.Min, max = range.Max });
        }
        axes.Add("C1", new { min = -180, max = 180 });
        axes.Add("C2", new { min = -180, max = 180 });
        axes.Add("B", new { min = 0, max = 90, home = source.Initial, design = source.Design, control = "Manual" });
        var images = source.Images.ToDictionary(item => item.Key == "Base" ? "Schema" : item.Key,
            item => new { path = item.Key + ".osd", sha256 = OsdTools.Hash(item.Value) }, StringComparer.Ordinal);
        double[] lathe = source.Setup.Holders.Lathe7;
        double[] axial = source.Setup.Holders.Axial11;
        var input = JsonSerializer.SerializeToElement(new
        {
            name = id,
            swiss = new
            {
                layout = "A", maxD = 40, maxZ = 1000, axes, bCenter = source.Center, thickness = source.Thickness,
                tools = new[]
                {
                    new { group = "LatheTools", slot = 1, number = 7, origin = new[] { lathe[2], -lathe[0], -lathe[1] } },
                    new { group = "AxialTools", slot = 1, number = 11, origin = new[] { -axial[1], -axial[0], -axial[2] } }
                }
            },
            images,
            // The legacy profile has its own tool-change state. Use an in-range
            // seed for the generic writer and preserve its separate limit audit.
            toolChange = new { positions = new { X1 = 0, Z1 = 0, Z2 = 0 } }
        });
        var draft = KinematicSwiss.Build(input, id, guid, out var tree);
        var machine = draft.Doc.Root!.Element("SCType")!;
        machine.Element("ToolChangeMachineState")!
            .SetAttributeValue("DefaultValue", (source.ToolChange ?? SwissToolChange.Template).State);
        var state = machine.Element("MachineStateParameters")!;
        foreach (string role in LinearRoles.Where(role => role != "Y2").Concat(["C1", "C2"]))
            state.Element("Axis" + role + "Pos")!.AddFirst(Value("Enabled", "True"));
        var dimensions = machine.Element("MachineDimensions")!;
        double z2 = tree.Nodes.Single(node => node.Address == "Z2").Max;
        dimensions.Element("MaxZ")!.SetAttributeValue("DefaultValue", z2);
        foreach (string name in new[] { "LatheTools", "ODDriveTools", "AxialTools", "CounterTools", "SubTools" })
        {
            var group = dimensions.Element(name)!;
            group.AddFirst(new[] { "OffsetX", "OffsetY", "OffsetZ", "Step" }.Select(key => Value(key, 0)));
            if (name == "AxialTools") group.AddFirst(Value("StepY", 0));
        }
        // Explicit inherited paths keep the image and holder audit independent
        // of a MachineMaker installation.
        var schema = machine.Element("Schema")!;
        var targets = schema.DescendantsAndSelf().Where(node => node == schema ||
            tree.Nodes.Any(axis => axis.Id == node.Name.LocalName))
            .ToDictionary(node => node.Name.LocalName, StringComparer.Ordinal);
        targets["AxisC1"].AddFirst(new XElement("MainSpindle"));
        targets["AxisC2"].AddFirst(new XElement("SubSpindle"));
        targets["AxisZ2"].Add(new XElement("SubSpindleTools"));
        targets["AxisX1"].Add(new XElement("ODTools", new XElement("ODTurnToolsBlock", new XElement("ODTurnTools"))));
        targets["AxisB"].AddFirst(new XElement("AxialBlock", new XElement("AxialBlockNode", new XElement("MainAxialTools"))));
        if (targets["Schema"].Element("ImageFile") is { } baseImage)
            baseImage.SetAttributeValue("DefaultValue", @"Images\Base.osd");
        foreach (string stem in source.ChStems ?? [])
        {
            string key = stem == "Base" ? "Schema" : stem;
            if (!targets.TryGetValue(key, out var target) || target.Element("ImageFile") is not { } link ||
                (string?)link.Attribute("DefaultValue") != $@"Images\{stem}.osd")
                throw new InvalidDataException("SWISS_CH_BINDING");
            link.SetAttributeValue("CHFileName", $@"Images\{stem}.ch");
        }
        return (draft.Doc, tree);
    }

    internal static ReadBack Read(XDocument doc, string id, string guid, KinematicTree model, SwissWorker.Plan plan,
        bool includeChains)
    {
        if (doc.Root is not { Name.LocalName: "SCCollection" } root ||
            root.Elements().ToArray() is not [var machine] ||
            (string?)machine.Attribute("Type") != "SwissLathe2ChannelTemplate" ||
            (string?)machine.Attribute("ID") != id || Field(machine, "GUID") != guid || Field(machine, "Name") != id ||
            Field(machine, "ToolChangeMachineState") != (plan.ToolChange ?? SwissToolChange.Template).State)
            throw new InvalidDataException("SWISS_IDENTITY_MISMATCH");
        var state = Element(machine, "MachineStateParameters");
        var dimensions = Element(machine, "MachineDimensions");
        var center = Element(dimensions, "BAxis");
        var schema = Element(machine, "Schema");
        if (Field(center, "Enabled") != "True" || Field(dimensions, "Y2Axis") != "True")
            throw new InvalidDataException("SWISS_AXIS_READBACK_FAILED");

        var savedAxes = new List<KinematicNode>();
        foreach (var node in model.Nodes)
        {
            if (node.Address is not { } role)
            {
                savedAxes.Add(node);
                continue;
            }
            var xmlNode = schema.Descendants(node.Id).Single();
            if (xmlNode.Parent?.Name.LocalName != node.Parent || xmlNode.Element("Direction") != null ||
                xmlNode.Element("Matrix") != null)
                throw new InvalidDataException("SWISS_TREE_READBACK_FAILED");
            var joint = Element(state, node.Id + "Pos");
            if (Field(joint, "Address") != role)
                throw new InvalidDataException("SWISS_AXIS_READBACK_FAILED");
            var read = node with
            {
                Min = Number(joint, "Min"), Max = Number(joint, "Max"), Home = Number(joint, "InitialValue"),
                Design = Number(joint, "DesignTimeValue"),
                Origin = role == "B" ? [Number(center, "CenterX"), Number(center, "CenterY"), Number(center, "CenterZ")] : node.Origin,
                Control = joint.Element("AxisControl") is { } control ? (string)control.Attribute("DefaultValue")! : "CNC"
            };
            if (read.Min != node.Min || read.Max != node.Max || read.Home != node.Home || read.Design != node.Design ||
                read.Control != node.Control || !read.Origin.SequenceEqual(node.Origin))
                throw new InvalidDataException("SWISS_AXIS_READBACK_FAILED");
            savedAxes.Add(read);
        }

        var poses = KinematicPoses.Solve(model with { Nodes = savedAxes.ToArray() }, null)
            .ToDictionary(pose => pose.Node.Id, pose => pose.World, StringComparer.Ordinal);
        var turnGroup = Element(dimensions, "LatheTools");
        var axialGroup = Element(dimensions, "AxialTools");
        var turn = Slot(turnGroup, "X1", "X1TurnBlockNode", out var turnOrigin);
        var axial = Slot(axialGroup, "B", "BTools1BlockNode", out var axialOrigin);
        var x1 = Element(Element(schema, "AxisY1"), "AxisX1");
        _ = Element(Element(Element(x1, "ODTools"), "ODTurnToolsBlock"), "ODTurnTools");
        _ = Element(Element(Element(Element(x1, "AxisB"), "AxialBlock"), "AxialBlockNode"), "MainAxialTools");
        _ = Element(Element(Element(schema, "AxisZ1"), "AxisC1"), "MainSpindle");
        _ = Element(Element(Element(Element(schema, "AxisX2"), "AxisZ2"), "AxisC2"), "SubSpindle");
        // The three remaining groups are declared but carry no enabled sockets.
        foreach (string group in new[] { "ODDriveTools", "CounterTools", "SubTools" })
        {
            var element = Element(dimensions, group);
            if (element.Elements().Any(slot => slot.Name.LocalName.StartsWith("Tool", StringComparison.Ordinal) &&
                Field(slot, "Enabled") != "False"))
                throw new InvalidDataException("SWISS_HOLDER_READBACK_FAILED");
        }
        // The two axial tool blocks share one declaration and are modeled on
        // opposite faces. No installed socket inventory is read here.
        var holders = new HolderReadback(0, 6, turn, axial);
        if (!holders.IsValid() || Number(axialGroup, "Thickness") != plan.Thickness)
            throw new InvalidDataException("SWISS_HOLDER_READBACK_FAILED");
        double[] x1Inverse = Inverse(poses["AxisX1"]);
        double[] bInX1 = KinematicPoses.Multiply(x1Inverse, poses["AxisB"]);
        CheckFrame(bInX1, plan.Setup.AxisB);
        CheckFrame(HolderFrame(turnOrigin), plan.Setup.Lathe7);
        CheckFrame(KinematicPoses.Multiply(bInX1, HolderFrame([-axialOrigin[2], axialOrigin[1], axialOrigin[0]])),
            plan.Setup.Axial11);

        var chains = includeChains ? SwissChains.FromBuiltIn(savedAxes, poses, turn, axial, plan.ReadY2) : null;
        plan.LinearLimits?.VerifyXml(machine);
        return new(null, turn.Enabled, axial.Enabled, holders, chains,
            includeChains ? poses["AxisX1"] : null, Source: BuiltIn);
    }

    private static Holder Slot(XElement group, string role, string block, out double[] position)
    {
        var first = Element(group, "Tool1");
        position = [Number(first, "X"), Number(first, "Y"), Number(first, "Z")];
        if (group.Elements().Any(slot => slot != first && slot.Name.LocalName.StartsWith("Tool", StringComparison.Ordinal) &&
            Field(slot, "Enabled") != "False"))
            throw new InvalidDataException("SWISS_HOLDER_READBACK_FAILED");
        double number = Number(first, "N");
        if (!double.IsInteger(number) || number is < 1 or > int.MaxValue)
            throw new InvalidDataException("SWISS_HOLDER_READBACK_FAILED");
        return new((int)number, role, block, "ToolHolderNode", "Fixed", Field(first, "Enabled") == "True");
    }

    private static double[] HolderFrame(double[] point) =>
        [0, 0, 1, point[0], -1, 0, 0, point[1], 0, -1, 0, point[2], 0, 0, 0, 1];

    private static double[] Inverse(double[] m) =>
        [m[0], m[4], m[8], -(m[0] * m[3] + m[4] * m[7] + m[8] * m[11]),
         m[1], m[5], m[9], -(m[1] * m[3] + m[5] * m[7] + m[9] * m[11]),
         m[2], m[6], m[10], -(m[2] * m[3] + m[6] * m[7] + m[10] * m[11]), 0, 0, 0, 1];

    private static void CheckFrame(double[] actual, double[] expected)
    {
        if (actual.Zip(expected).Any(value => !(Math.Abs(value.First - value.Second) <= 1e-8)))
            throw new InvalidDataException("SWISS_FRAME_MISMATCH");
    }

    private static XElement Element(XElement parent, string name) =>
        parent.Elements(name).ToArray() is [var element] ? element : throw new InvalidDataException("SWISS_READBACK_FAILED");

    private static string Field(XElement parent, string name) =>
        (string?)Element(parent, name).Attribute("DefaultValue") ?? throw new InvalidDataException("SWISS_READBACK_FAILED");

    private static double Number(XElement parent, string name) =>
        (double?)Element(parent, name).Attribute("DefaultValue") ?? throw new InvalidDataException("SWISS_READBACK_FAILED");

    internal static Func<string, object?> LinearNodes(object mechanism, Type roleType) =>
        role => ((dynamic)mechanism).GetNodeByNodeType((dynamic)Enum.Parse(roleType, role));
}
