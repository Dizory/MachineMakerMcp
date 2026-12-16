using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "attach_robot_parallel_gripper", ReadOnly = false, Idempotent = false),
     Description("Подключить губки generate_parallel_gripper к существующему штатному GenericToolBlock " +
        "в развёрнутом XML робота. Возвращает draftArguments для упаковки XML и OSD.")]
    public static Task<string> AttachRobotParallelGripper(
        [Description("Локальный развёрнутый XML робота.")] string path,
        [Description("SHA-256 входного XML.")] string sha256,
        [Description("Идентификатор существующего GenericToolBlock под ToolBlockSelector.")] string toolBlockId,
        [Description("Ответ generate_parallel_gripper для самостоятельного захвата.")] JsonElement generated,
        [Description("Привязки {ID:{path,sha256}} для остальных моделей исходного шаблона.")] JsonElement images,
        CancellationToken cancellationToken = default,
        [Description("Динамический TCP {jaw:primary|secondary, position:[X,Y,Z], rotation:[R1,R2,R3,R4?]}. Поля ToolData в системе выбранной губки.")]
        JsonElement? dynamicTcp = null) => Run(cancellationToken, async () =>
    {
        var source = await Snapshot(path, sha256, cancellationToken, ".xml", limit: LinksXmlLimit);
        var document = LoadDraftXml(source);
        var result = KinematicRobotGripper.Attach(document, toolBlockId, generated, images, dynamicTcp);
        var folder = StepImageDirectory.CreateKinematicDraft();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = KinematicEditor.Bytes(document);
            string hash = Hash(bytes);
            const string filename = "robot-gripper.xml";
            folder.Write(filename, bytes, hash);
            return new
            {
                schema = "mm.native-robot-gripper/1", toolBlockId, result.AxisParameter, result.Jaws,
                draftArguments = new
                {
                    definition = new
                    {
                        name = result.Name, template = new { path = Path.Combine(folder.Path, filename), sha256 = hash },
                        images = result.Images
                    }
                }
            };
        }
        catch
        {
            folder.Cleanup();
            throw;
        }
    });
}

internal static class KinematicRobotGripper
{
    internal sealed record Attachment(string Name, string AxisParameter, string[] Jaws, JsonObject Images);

    internal static Attachment Attach(XDocument document, string toolBlockId, JsonElement generated, JsonElement images, JsonElement? dynamicTcp = null)
    {
        if (document.Root?.Name != "SCCollection" ||
            document.Root.Elements("SCType").Where(node => node.Element("Schema") != null).ToArray() is not [var machine] ||
            (Type(machine) != "AbstractArticulatedRobot" && !KinematicStandard.IsRobotLayout(Type(machine) ?? "")))
            throw Error("expected an expanded robot schema");
        var schema = machine.Element("Schema")!;
        var state = machine.Element("MachineStateParameters") ?? throw Error("missing MachineStateParameters");
        var imagesOutput = JsonNode.Parse(images.GetRawText()) as JsonObject ?? throw Error("images must be an object");
        var block = One(schema.Descendants(), toolBlockId);
        if (Type(block) != "GenericToolBlock" || block.Parent is not { } connector ||
            Type(connector) != "TMachineNode" || !True(connector, "IsConnector") ||
            connector.Parent is not { } container)
            throw Error("expected a GenericToolBlock under a native robot connector");
        var selector = Id(container) == "MultiToolBlock" ? container.Parent : container;
        if (selector == null || Id(selector) != "ToolBlockSelector" || True(selector, "IsTemplatedTBS") ||
            connector.Elements().Count(node => Type(node) == "GenericToolBlock") != 1)
            throw Error("expected a concrete ToolBlockSelector");
        RequireIdentity(connector);
        RequireIdentity(block);
        var tcpWrapper = block.Elements().Where(node => Type(node) == "GenericToolWrapper").ToArray();
        if (tcpWrapper is not [var wrapper] || True(block, "IsDynamicTools"))
            throw Error("expected one fixed GenericToolWrapper directly under GenericToolBlock");
        var toolData = One(wrapper.Elements(), "ToolData");
        var holder = wrapper.Elements().Where(node => Type(node) == "TMillToolHolder").ToArray();
        if (holder is not [var tool] || Value(One(toolData.Elements(), "ToolID")) != Id(tool))
            throw Error("ToolData.ToolID must reference the native holder");
        foreach (var coordinate in new[] { "X", "Y", "Z", "R1", "R2", "R3" })
            if (!double.TryParse(Value(One(toolData.Elements(), coordinate)), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
                throw Error("standalone native TCP calibration is required");

        if (generated.ValueKind != JsonValueKind.Object || !generated.TryGetProperty("schema", out var version) ||
            version.GetString() != "mm.parallel-gripper/1")
            throw Error("expected output from generate_parallel_gripper");
        var definition = generated.GetProperty("definition");
        var gripper = KinematicTree.ForPreview(definition);
        string mountId = generated.GetProperty("mount").GetString()!;
        string tcpId = generated.GetProperty("tcp").GetString()!;
        var mount = gripper.Nodes.SingleOrDefault(node => node.Id == mountId);
        if (mount is not { Parent: "Base", Kind: "fixed" } || mount.Origin.Any(x => x != 0) || mount.Rotation.Any(x => x != 0) ||
            gripper.Nodes.Length != 5)
            throw Error("expected a standalone gripper with the frame of the native mounting connector");
        var gripperTcp = gripper.Nodes.SingleOrDefault(node => node.Id == tcpId);
        if (gripperTcp is not { Kind: "tool" } || gripperTcp.Parent != mountId ||
            gripperTcp.Applications is not ["Gripper"])
            throw Error("missing generated Gripper TCP");
        var jaws = gripper.Nodes.Where(node => node.Parent == mountId && node.Kind == "linear")
            .OrderBy(node => node.Drive != null).ToArray();
        if (jaws is not [var primary, var secondary] || primary.Address == null || primary.ParameterId == null ||
            primary.ClampId == null || secondary.Drive is not { Nonlinear: false, RootRatio: 1, RootOffset: 0 } drive ||
            drive.RootId != primary.Id)
            throw Error("expected two linear jaws sharing one clamp parameter");
        var ids = schema.Descendants().Where(OsdTools.IsBranchElement).Select(Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (jaws.Any(jaw => !ids.Add(jaw.Id)) || state.Elements().Any(parameter =>
                string.Equals(Id(parameter), primary.ParameterId, StringComparison.OrdinalIgnoreCase) ||
                parameter.Elements().Any(field => Id(field) == "Address" &&
                    string.Equals(Value(field), primary.Address, StringComparison.OrdinalIgnoreCase))))
            throw Error("jaw ID, parameter or address already exists in the robot");
        var candidates = block.Descendants().Where(node => Id(node) == "SpotAxesNode" ||
            Type(node) is "SpotAxesNode" or "AxesWrapper").ToArray();
        if (candidates.Length > 1 || candidates.Length == 1 &&
            candidates[0].Parent != block)
            throw Error("expected a unique direct SpotAxesNode/AxesWrapper");

        var sourceSchema = KinematicXml.Build(gripper, definition, "GripperSource", Guid.NewGuid());
        var axesWrapper = candidates.SingleOrDefault() ??
            new XElement("SCType", new XAttribute("ID", "SpotAxesNode"),
                new XAttribute("Type", "TMachineNode"), new XAttribute("Caption", "SpotAxesNode"));
        RequireIdentity(axesWrapper);
        var axisParameter = One(sourceSchema.Descendants("MachineStateParameters").Single().Elements(), primary.ParameterId);
        state.Add(new XElement(axisParameter));
        if (axesWrapper.Parent == null) block.Add(axesWrapper);
        var existingAxes = axesWrapper.Elements().Where(OsdTools.IsBranchElement).ToArray();
        if (existingAxes.Any(axis => Type(axis) != "TMachineAxis"))
            throw Error("unsupported branch in native axes wrapper");
        bool additional = existingAxes.Any(axis => !True(axis, "IsAdditionalAxis"));
        string[] jawIds = [primary.Id, additional ? primary.Id + "_Clone1" : secondary.Id];
        if (additional && !ids.Add(jawIds[1]))
            throw Error("additional jaw clone ID already exists");
        var jawElements = new XElement[jaws.Length];
        for (int i = 0; i < jaws.Length; i++)
        {
            var jaw = jaws[i];
            var node = new XElement(One(sourceSchema.Descendants().Where(OsdTools.IsBranchElement), jaw.Id));
            if (additional)
            {
                node.SetAttributeValue("IsAdditionalAxis", "True");
                if (i == 1) node.SetAttributeValue("IsClonedByNode", "True");
            }
            if (jawIds[i] != jaw.Id)
            {
                node.SetAttributeValue("ID", jawIds[i]);
                node.Element("ImageFile")!.SetAttributeValue("DefaultValue", $@"Images\{jawIds[i]}.osd");
            }
            jawElements[i] = node;
            axesWrapper.Add(node);
            AddBinding(jaw, jawIds[i]);
        }

        if (dynamicTcp is { } calibration)
        {
            var fields = KinematicTree.Fields(calibration, "dynamicTcp", "jaw", "position", "rotation");
            string jaw = KinematicTree.ReadText(fields["jaw"], "dynamicTcp.jaw");
            int index = jaw switch
            {
                "primary" => 0,
                "secondary" => 1,
                _ => throw Error("dynamicTcp.jaw must be primary or secondary")
            };
            var position = CalibrationValues(fields["position"], 3);
            var rotation = CalibrationValues(fields["rotation"], toolData.Element("R4") != null ? 4 : 3);
            if (toolData.Element("ParentNodeCompensation") != null)
                throw Error("existing ToolData compensation must be resolved before changing TCP ownership");
            for (int i = 0; i < position.Length; i++)
                One(toolData.Elements(), "XYZ"[i].ToString()).SetAttributeValue("DefaultValue", position[i]);
            for (int i = 0; i < rotation.Length; i++)
                One(toolData.Elements(), "R" + (i + 1)).SetAttributeValue("DefaultValue", rotation[i]);
            wrapper.Remove();
            jawElements[index].Add(wrapper);
            block.SetAttributeValue("IsDynamicTools", "True");
        }
        if (mount.Image != null && string.IsNullOrEmpty(Value(block.Element("ImageFile"))))
        {

            block.Elements("ImageFile").Remove();
            block.AddFirst(new XElement("ImageFile", new XAttribute("DefaultValue", $@"Images\{toolBlockId}.osd")));
            AddBinding(mount, toolBlockId);
        }
        tool.Elements().Where(node => Id(node) == "SupportedToolTypes").Remove();
        tool.Add(new XElement("SupportedToolTypes", new XElement("Gripper", new XAttribute("DefaultValue", "True"))));

        KinematicRobotEffector.SetMetadata(block, "CompositeEndEffector");
        return new Attachment((string?)machine.Attribute("Caption") ?? "Robot", primary.ParameterId,
            jawIds, imagesOutput);

        void AddBinding(KinematicNode node, string key)
        {
            if (node.Image is not { Frame: "local" } image || imagesOutput.ContainsKey(key))
                throw Error("expected a distinct local OSD binding for " + key);
            imagesOutput.Add(key, JsonSerializer.SerializeToNode(new { image.Path, image.Sha256 }, JsonSerializerOptions.Web));
        }
    }

    private static double[] CalibrationValues(JsonElement input, int count)
    {
        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() != count)
            throw Error("invalid number of dynamic TCP calibration values");
        return input.EnumerateArray().Select(value =>
            value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double n) && float.IsFinite((float)n)
                ? n : throw Error("dynamic TCP calibration requires finite numbers")).ToArray();
    }

    private static void RequireIdentity(XElement element)
    {
        var matrix = KinematicClones.Matrix(element);
        if (matrix.Where((value, i) => Math.Abs(value - (i % 5 == 0 ? 1 : 0)) > 1e-10).Any())
            throw Error("expected identity mounting frame at " + Id(element));
    }

    private static XElement One(IEnumerable<XElement> nodes, string id) =>
        nodes.Where(node => Id(node) == id).Take(2).ToArray() is [var match]
            ? match : throw Error("missing or ambiguous " + id);

    private static string Id(XElement node) => KinematicCollisions.Id(node);
    private static string? Type(XElement node) => KinematicTemplateEditor.Type(node);
    private static string? Value(XElement? node) => (string?)node?.Attribute("DefaultValue");
    private static bool True(XElement node, string key) =>
        string.Equals((string?)node.Attribute(key), "true", StringComparison.OrdinalIgnoreCase);
    private static McpException Error(string reason) => new("KINEMATIC_ROBOT_GRIPPER: " + reason);
}
