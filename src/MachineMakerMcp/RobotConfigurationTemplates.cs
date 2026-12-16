using System.Buffers;
using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Flips = MachineMakerMcp.RobotControllerConfigurationCodec.Flips;

namespace MachineMakerMcp;

[McpServerToolType]
public static partial class RobotConfigurationTemplates
{
    [McpServerTool(Name = "map_robot_controller_configuration_template", ReadOnly = true, Idempotent = true),
     Description("Читать и строить конфигурацию неизвестного контроллера по наблюдаемым JSON-шаблонам ветвей с именованными полями.")]
    public static string MapRobotControllerConfigurationTemplate(
        [Description("Имя модели и варианта контроллера.")] string controller,
        [Description("Массив {flips,template}. Лист {\"$field\":\"имя\"} обозначает переменное скалярное поле JSON.")] JsonElement branches,
        [Description("Полезная нагрузка для чтения.")] JsonElement? configuration = null,
        [Description("Явные flipA1, flipA3, flipA5 для записи.")] JsonElement? flips = null,
        [Description("Значения всех именованных полей при записи.")] JsonElement? fields = null)
    {
        if (string.IsNullOrWhiteSpace(controller) || branches.ValueKind != JsonValueKind.Array ||
            branches.GetArrayLength() is < 1 or > 8 || configuration.HasValue == flips.HasValue ||
            (configuration.HasValue && fields.HasValue))
            throw Error("expected a controller, one to eight branches, and either configuration or flips with any required fields");

        var profiles = new Dictionary<Flips, Pattern>();
        foreach (var row in branches.EnumerateArray())
        {
            var members = KinematicTree.Fields(row, "branches[]", "flips", "template");
            var branch = ReadFlips(members["flips"]);
            var template = members["template"];
            var names = new HashSet<string>(StringComparer.Ordinal);
            Validate(template, names, 0);
            if (!profiles.TryAdd(branch, new Pattern(template, names)))
                throw Error("branch flip tuples must be unique");
        }

        if (configuration.HasValue)
        {
            Validate(configuration.Value, null, 0);
            var (branch, captured) = Read(configuration.Value);
            return Result(configuration.Value, branch, captured);
        }

        var requested = ReadFlips(flips!.Value);
        if (!profiles.TryGetValue(requested, out var pattern))
            throw Error("flip tuple is absent from the controller templates");
        var supplied = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (fields.HasValue)
        {
            if (fields.Value.ValueKind != JsonValueKind.Object)
                throw Error("fields must be an object");
            foreach (var field in fields.Value.EnumerateObject())
                if (!IsScalar(field.Value) || !supplied.TryAdd(field.Name, field.Value))
                    throw Error("fields must be unique scalar values");
        }
        if (!pattern.Names.SetEquals(supplied.Keys))
            throw Error("fields must contain exactly the placeholders of the selected branch");

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, pattern.Template, supplied);
        }
        if (buffer.WrittenCount > 1024 * 1024) throw Error("rendered configuration exceeds 1 MiB");
        using var rendered = JsonDocument.Parse(buffer.WrittenMemory);
        // Verify the output through the same recognition rules as an incoming payload.
        var (matched, values) = Read(rendered.RootElement);
        if (matched != requested)
            throw Error("encoded configuration identifies a different branch");
        return Result(rendered.RootElement, matched, values);

        (Flips Branch, Dictionary<string, JsonElement> Fields) Read(JsonElement payload)
        {
            Flips? match = null;
            Dictionary<string, JsonElement>? captured = null;
            foreach (var (candidate, profile) in profiles)
            {
                var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                if (!Matches(profile.Template, payload, values)) continue;
                if (match != null) throw Error("configuration matches more than one branch template");
                match = candidate;
                captured = values;
            }
            return match == null
                ? throw Error("configuration matches no branch template")
                : (match, captured!);
        }

        string Result(JsonElement payload, Flips branch, Dictionary<string, JsonElement> values) =>
            JsonSerializer.Serialize(new
            {
                schema = "mm.controller-configuration-template/1", controller,
                configuration = payload, flips = branch, fields = values
            }, JsonSerializerOptions.Web);
    }

    private static Flips ReadFlips(JsonElement value)
    {
        var fields = KinematicTree.Fields(value, "flips", "flipA1", "flipA3", "flipA5");
        return new Flips(Read("flipA1"), Read("flipA3"), Read("flipA5"));

        bool Read(string name) => fields[name].ValueKind is JsonValueKind.True or JsonValueKind.False
            ? fields[name].GetBoolean() : throw Error(name + " must be an explicit boolean");
    }

    private static void Validate(JsonElement value, HashSet<string>? placeholders, int depth)
    {
        if (depth > 24) throw Error("configuration is nested too deeply");
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            {
                if (!names.Add(field.Name)) throw Error("duplicate JSON property " + field.Name);
                Validate(field.Value, placeholders, depth + 1);
            }
            if (placeholders != null && value.TryGetProperty("$field", out var placeholder))
            {
                if (names.Count != 1 || placeholder.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(placeholder.GetString()))
                    throw Error("expected a single nonempty string in a $field placeholder");
                placeholders.Add(placeholder.GetString()!);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in value.EnumerateArray()) Validate(child, placeholders, depth + 1);
        }
        else if (!IsScalar(value))
        {
            throw Error("expected a JSON value");
        }
    }

    private static bool Matches(JsonElement pattern, JsonElement value, Dictionary<string, JsonElement> captures)
    {
        if (pattern.ValueKind == JsonValueKind.Object && pattern.TryGetProperty("$field", out var placeholder))
        {
            if (!IsScalar(value)) return false;
            string name = placeholder.GetString()!;
            return captures.TryAdd(name, value) || JsonElement.DeepEquals(captures[name], value);
        }
        if (pattern.ValueKind != value.ValueKind) return false;
        if (pattern.ValueKind == JsonValueKind.Object)
        {
            if (pattern.EnumerateObject().Count() != value.EnumerateObject().Count()) return false;
            return pattern.EnumerateObject().All(field =>
                value.TryGetProperty(field.Name, out var child) && Matches(field.Value, child, captures));
        }
        if (pattern.ValueKind == JsonValueKind.Array)
        {
            return pattern.GetArrayLength() == value.GetArrayLength() &&
                pattern.EnumerateArray().Zip(value.EnumerateArray()).All(pair => Matches(pair.First, pair.Second, captures));
        }
        return JsonElement.DeepEquals(pattern, value);
    }

    private static void Write(Utf8JsonWriter writer, JsonElement template, Dictionary<string, JsonElement> fields)
    {
        if (writer.BytesCommitted + writer.BytesPending > 1024 * 1024)
            throw Error("rendered configuration exceeds 1 MiB");
        switch (template.ValueKind)
        {
            case JsonValueKind.Object when template.TryGetProperty("$field", out var placeholder):
                fields[placeholder.GetString()!].WriteTo(writer);
                break;
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var field in template.EnumerateObject())
                {
                    writer.WritePropertyName(field.Name);
                    Write(writer, field.Value, fields);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var child in template.EnumerateArray()) Write(writer, child, fields);
                writer.WriteEndArray();
                break;
            default:
                template.WriteTo(writer);
                break;
        }
    }

    private static bool IsScalar(JsonElement value) => value.ValueKind is
        JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null;

    private static McpException Error(string message) => new("KINEMATIC_CONTROLLER_CONFIGURATION_TEMPLATE: " + message);

    private sealed record Pattern(JsonElement Template, HashSet<string> Names);
}
