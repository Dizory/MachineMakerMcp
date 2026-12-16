using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "attach_robot_rigid_effector", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Устанавливает локальную OSD-модель неподвижного EndEffector в подготовленный GenericToolBlock робота, сохраняя исходный TCP.")]
    public static Task<string> AttachRobotRigidEffector(
        string path, string sha256, string toolBlockId,
        [Description("Локальная OSD-модель в системе GenericToolBlock, {path,sha256}.")] JsonElement body,
        [Description("Привязки {ID:{path,sha256}} для остальных моделей шаблона.")] JsonElement images,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        var document = LoadDraftXml(await Snapshot(path, sha256, cancellationToken, ".xml", limit: LinksXmlLimit));
        var fields = KinematicTree.Fields(body, "body", "path", "sha256");
        string bodyPath = KinematicTree.ReadText(fields["path"], "body.path");
        string bodySha = KinematicTree.ReadText(fields["sha256"], "body.sha256");
        var data = await Snapshot(bodyPath, bodySha, cancellationToken, ".osd");
        OsdExchange.Read(data, cancellationToken, out _);
        var bindings = KinematicRobotEffector.AttachRigid(document, toolBlockId, body, images);
        var folder = StepImageDirectory.CreateKinematicDraft();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = KinematicEditor.Bytes(document);
            string hash = Hash(bytes);
            const string filename = "robot-effector.xml";
            folder.Write(filename, bytes, hash);
            return new
            {
                schema = "mm.native-robot-effector/1", toolBlockId, mechanism = "EndEffector",
                draftArguments = new
                {
                    definition = new
                    {
                        template = new { path = Path.Combine(folder.Path, filename), sha256 = hash },
                        images = bindings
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

internal static class KinematicRobotEffector
{
    internal static JsonObject AttachRigid(XDocument document, string id, JsonElement body, JsonElement images)
    {
        var block = document.Descendants("SCType").Where(element => Id(element) == id).Take(2).ToArray();
        if (block is not [var tool] || !InRobotSelector(tool) || HasAxes(tool) ||
            (string?)tool.Attribute("IsDynamicTools") == "True" ||
            tool.Elements("SCType").Where(element => Type(element) == "GenericToolWrapper").ToArray() is not [var wrapper] ||
            wrapper.Elements("ToolData").ToArray() is not [var tcp] ||
            wrapper.Elements("SCType").Where(element => Type(element) == "TMillToolHolder").ToArray() is not [var holder] ||
            (string?)tcp.Element("ToolID")?.Attribute("DefaultValue") != Id(holder) ||
            new[] { "X", "Y", "Z", "R1", "R2", "R3" }.Any(key =>
                !double.TryParse((string?)tcp.Element(key)?.Attribute("DefaultValue"),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double value)
                || !double.IsFinite(value)))
            throw new McpException("ROBOT_EFFECTOR: expected a rigid GenericToolBlock with one fixed calibrated TCP");
        var bindings = JsonNode.Parse(images.GetRawText()) as JsonObject
            ?? throw new McpException("ROBOT_EFFECTOR: images must be an object");
        if (!bindings.TryAdd(id, JsonNode.Parse(body.GetRawText())))
            throw new McpException("ROBOT_EFFECTOR: omit the target block's old image binding");
        tool.Elements("ImageFile").Remove();
        tool.Add(new XElement("ImageFile", new XAttribute("DefaultValue", $@"Images\{id}.osd")));
        SetMetadata(tool, "EndEffector");
        return bindings;
    }

    internal static bool InRobotSelector(XElement tool)
    {
        if (Type(tool) != "GenericToolBlock" || tool.Parent is not { } connector ||
            Type(connector) != "TMachineNode" || (string?)connector.Attribute("IsConnector") != "True" ||
            connector.Parent is not { } container)
            return false;
        var selector = Id(container) == "MultiToolBlock" ? container.Parent : container;
        return selector != null && Id(selector) == "ToolBlockSelector" &&
            (string?)selector.Attribute("IsTemplatedTBS") != "True" &&
            tool.Ancestors("Schema").Any(schema => schema.Parent is { } machine &&
                (Type(machine) == "AbstractArticulatedRobot" || KinematicStandard.IsRobotLayout(Type(machine) ?? "")));
    }

    internal static bool HasAxes(XElement tool) => tool.Elements("SCType").Any(element =>
        (Id(element) == "SpotAxesNode" || Type(element) is "SpotAxesNode" or "AxesWrapper") &&
        element.Descendants("SCType").Any(axis => Type(axis) == "TMachineAxis"));

    internal static void SetMetadata(XElement tool, string mechanism)
    {
        Set("MechanismFamily", "EndEffector");
        Set("MechanismType", mechanism);
        if (!Guid.TryParseExact((string?)tool.Elements("SCType").FirstOrDefault(e => Id(e) == "MechanismGuid")
                ?.Attribute("DefaultValue"), "D", out _))
            Set("MechanismGuid", Guid.NewGuid().ToString("D"));
        if (!tool.Elements("SCType").Any(e => Id(e) == "MechanismBrand"))
            Set("MechanismBrand", "");

        void Set(string key, string value)
        {
            tool.Elements("SCType").Where(e => Id(e) == key).Remove();
            tool.Add(new XElement("SCType", new XAttribute("ID", key), new XAttribute("Type", "String"),
                new XAttribute("DefaultValue", value)));
        }
    }

    private static string Id(XElement node) => KinematicCollisions.Id(node);
    private static string? Type(XElement node) => KinematicTemplateEditor.Type(node);
}
