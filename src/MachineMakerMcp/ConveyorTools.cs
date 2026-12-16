using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class ConveyorTools
{
    [McpServerTool(Name = "inspect_sectional_conveyor", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Извлечь маршрут из XML одного конвейера без загрузки OSD и MachineCore. Для создания новой версии измените creationArguments и передайте их в create_sectional_conveyor. Не переносит ручные правки геометрии и оформления.")]
    public static async Task<string> InspectSectionalConveyor(
        [Description("Локальный XML со встроенным ConveyorDefinition v1.")] string path,
        CancellationToken cancellationToken,
        [Description("Ожидаемый SHA-256 файла при повторном обращении.")] string? sourceSha256 = null)
    {
        var bytes = await OsdTools.Snapshot(path, sourceSha256?.ToLowerInvariant(), cancellationToken,
            ".xml", optional: true, limit: 4 * 1024 * 1024);
        const string invalid = "CONVEYOR_XML_INVALID";
        try
        {
            var doc = OsdTools.LoadDraftXml(bytes);
            static XElement[] Fields(XElement parent, string id) =>
                parent.Elements("SCType").Where(e => (string?)e.Attribute("ID") == id).ToArray();
            if (doc.Root?.Name != "SCCollection" ||
                doc.Root.Elements("SCType").Elements("Schema").Elements("SCType")
                    .Where(e => Fields(e, "MechanismType") is [var type] &&
                        (string?)type.Attribute("DefaultValue") == "Conveyor").ToArray() is not [var conveyor] ||
                Fields(conveyor, "MechanismParameters") is not [var parameters] ||
                Fields(parameters, "ConveyorDefinition") is not [var payload] ||
                (string?)payload.Attribute("DefaultValue") is not { Length: > 0 } encoded)
                throw new McpException(invalid);
            using var json = JsonDocument.Parse(Convert.FromBase64String(encoded));
            var job = new ConveyorWorker.Job((string?)conveyor.Attribute("Caption") ?? "Conveyor", json.RootElement);
            ConveyorWorker.Validate(job);
            return JsonSerializer.Serialize(new
            {
                sourceSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                creationArguments = job, sectionCount = job.Definition.GetProperty("sections").GetArrayLength(),
                scope = "definitionOnly", geometryChecked = false
            }, JsonSerializerOptions.Web);
        }
        catch (Exception ex) when (ex is FormatException or System.Xml.XmlException or JsonException or InvalidDataException)
        {
            throw new McpException(invalid);
        }
    }

    [McpServerTool(Name = "create_sectional_conveyor", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Собрать нативный секционный конвейер MachineMaker из определения маршрута и сохранить новую XML-схему с OSD в изолированном каталоге.")]
    public static async Task<string> CreateSectionalConveyor(
        [Description("Название конвейера.")] string caption,
        [Description("Объект ConveyorDefinition v1 с массивами sections, connections, drives, zones, sensors, stations, sources, sinks. Виды секций straightBelt, curvedBelt, inclinedBelt, roller. Размеры в мм, ориентация start.rotation в виде кватерниона [x,y,z,w].")] JsonElement definition,
        CancellationToken cancellationToken)
    {
        var job = new ConveyorWorker.Job(caption, definition);
        try { ConveyorWorker.Validate(job); }
        catch (InvalidDataException) { throw new McpException(ConveyorWorker.InputError); }

        return await DraftProcess.Run(false, job, TimeSpan.FromSeconds(90), cancellationToken, (text, workspace, token) =>
        {
            token.ThrowIfCancellationRequested();
            var result = JsonSerializer.Deserialize<ConveyorWorker.Receipt>(text);
            if (result == null || result.Id.Length != 35 || !result.Id.StartsWith("MM_", StringComparison.Ordinal) ||
                !Guid.TryParseExact(result.Id[3..], "N", out _) ||
                result.Version is not ("19.0.0.5" or "20.0.1.7") || result.Images.Length == 0 ||
                result.Images.Any(name => !name.EndsWith(".osd", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(name[..^4], "D", out _)))
                throw new McpException("CONVEYOR_READBACK_FAILED");

            string directory = Path.Combine(workspace, result.Id);
            string xml = Path.Combine(directory, result.Id + ".xml");
            if (!File.Exists(xml) || result.Images.Any(name => !File.Exists(Path.Combine(directory, "Images", name))))
                throw new McpException("CONVEYOR_READBACK_FAILED");
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                directory, xml, result.Id, editorVersion = result.Version, sectionCount = result.Sections,
                images = result.Images, xmlSha256 = result.XmlSha256, readBack = true,
                readBackScope = "definitionAndRebuiltGeometry", geometryRebuilt = true,
                editorVerified = false, motionChecked = false
            }, JsonSerializerOptions.Web));
        });
    }
}
