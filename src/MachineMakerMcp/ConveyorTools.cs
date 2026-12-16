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
     Description("Извлечь встроенный маршрут и сценарий движения из XML сборки MCP или маршрут прежнего нативного конвейера. " +
         "Для новой версии измените creationArguments и передайте их в create_sectional_conveyor. Ручные правки OSD и оформления не переносятся.")]
    public static async Task<string> InspectSectionalConveyor(
        [Description("Локальный XML со встроенным определением маршрута ConveyorDefinition v1.")] string path,
        CancellationToken cancellationToken,
        [Description("Ожидаемый SHA-256 файла при повторном обращении.")] string? sourceSha256 = null)
    {
        var bytes = await OsdTools.Snapshot(path, sourceSha256?.ToLowerInvariant(), cancellationToken,
            ".xml", optional: true, limit: 4 * 1024 * 1024);
        const string invalid = "CONVEYOR_XML_INVALID";
        try
        {
            var job = ReadEmbedded(OsdTools.LoadDraftXml(bytes));
            var motion = job.Scenario.HasValue
                ? ConveyorMotionDraft.Read(job, ConveyorRoute.Read(job), cancellationToken).Describe(cancellationToken) : null;
            return JsonSerializer.Serialize(new
            {
                sourceSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                creationArguments = job, sectionCount = job.Definition.GetProperty("sections").GetArrayLength(),
                scope = motion == null ? "definitionOnly" : "definitionAndScenario", geometryChecked = false, motion
            }, JsonSerializerOptions.Web);
        }
        catch (Exception ex) when (ex is FormatException or System.Xml.XmlException or JsonException or InvalidDataException)
        {
            throw new McpException(invalid);
        }
    }

    [McpServerTool(Name = "create_sectional_conveyor", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Построить секционный конвейер и сохранить XML с OSD. " +
         "При наличии сценария создаёт подвижные оси и модели грузов и возвращает координаты осей в моменты сценария. " +
         "Возвращает creationArguments для повторной правки.")]
    public static Task<string> CreateSectionalConveyor(
        [Description("Название конвейера.")] string caption,
        [Description("Объект ConveyorDefinition v1 с массивами sections, connections, drives, zones, sensors, stations, sources, sinks. " +
            "Виды секций straightBelt, curvedBelt, inclinedBelt, roller. Размеры в мм. Ориентация start.rotation — горизонтальный кватернион [x,y,z,w]; " +
            "при единичном кватернионе маршрут идёт по +Y. Соединения требуют совпадения положения, направления и ширины.")] JsonElement definition,
        CancellationToken cancellationToken,
        [Description("Сценарий preview_conveyor_motion. Высота коробки height задаётся в мм, по умолчанию 50. " +
            "axisMode:routeAxis создаёт независимый Path, Path2 и далее для каждого груза по маршруту; на одиночной горизонтальной дуге координаты в градусах, на профильном маршруте в мм. " +
            "axisMode:timeAxis создаёт параметр Time в секундах для всех грузов с допусками positionToleranceMm и angleToleranceDeg. " +
            "Сценарий сохраняется в XML. При воспроизведении координаты из motion.samples[].axisPositions подаются извне.")]
        JsonElement? scenario = null)
    {
        try
        {
            var result = ConveyorWorker.Build(new(caption, definition, scenario), cancellationToken);
            return Task.FromResult(JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
        }
        catch (InvalidDataException ex) { throw new McpException(ex.Message); }
    }

    internal static ConveyorWorker.Job ReadEmbedded(XDocument doc)
    {
        const string invalid = "CONVEYOR_XML_INVALID";
        if (doc.Root?.Name != "SCCollection") throw new InvalidDataException(invalid);
        var matches = new List<(XElement Owner, XElement Payload)>();
        foreach (var node in doc.Root.Elements("SCType").Elements("Schema").Elements("SCType"))
        {
            matches.AddRange(Fields(node, ConveyorWorker.PayloadId).Select(value => (node, value)));
            if (Fields(node, "MechanismType") is [var type] && (string?)type.Attribute("DefaultValue") == "Conveyor" &&
                Fields(node, "MechanismParameters") is [var parameters])
                matches.AddRange(Fields(parameters, "ConveyorDefinition").Select(value => (node, value)));
        }
        if (matches.Count != 1) throw new InvalidDataException(invalid);
        var (owner, payload) = matches[0];
        var scenarioFields = Fields(owner, ConveyorWorker.ScenarioId);
        if (scenarioFields.Length > 1 || scenarioFields.Length == 1 && (string?)payload.Attribute("ID") != ConveyorWorker.PayloadId)
            throw new InvalidDataException(invalid);
        var job = new ConveyorWorker.Job((string?)owner.Attribute("Caption") ?? "Conveyor", Decode(payload),
            scenarioFields.Length == 1 ? Decode(scenarioFields[0]) : null);
        ConveyorWorker.Validate(job);
        return job;

        static XElement[] Fields(XElement parent, string id) =>
            parent.Elements("SCType").Where(e => (string?)e.Attribute("ID") == id).ToArray();

        static JsonElement Decode(XElement payload)
        {
            if ((string?)payload.Attribute("DefaultValue") is not { Length: > 0 } encoded)
                throw new InvalidDataException(invalid);
            using var json = JsonDocument.Parse(Convert.FromBase64String(encoded));
            return json.RootElement.Clone();
        }
    }
}
