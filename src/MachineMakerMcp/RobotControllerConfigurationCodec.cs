using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class RobotControllerConfigurationCodec
{
    public sealed record Flips(bool FlipA1, bool FlipA3, bool FlipA5);

    [McpServerTool(Name = "map_robot_controller_configuration", ReadOnly = true, Idempotent = true),
     Description("Преобразовать код конфигурации контроллера и тройку flipA1/flipA3/flipA5 по явной таблице модели контроллера.")]
    public static string MapRobotControllerConfiguration(
        [Description("Имя модели и варианта контроллера для отчёта.")] string controller,
        [Description("Таблица кодов. Код передаётся строкой, даже когда состоит из цифр. Значения содержат flipA1, flipA3, flipA5.")] JsonElement table,
        [Description("Укажите code для декодирования или flips для кодирования.")] string? code = null,
        Flips? flips = null)
    {
        if (string.IsNullOrWhiteSpace(controller) || table.ValueKind != JsonValueKind.Object ||
            (code == null) == (flips == null))
            throw new McpException("Expected a named controller, a code table and either one code or one flip tuple.");
        var byCode = new Dictionary<string, Flips>(StringComparer.Ordinal);
        var byFlips = new Dictionary<Flips, string>();
        foreach (var row in table.EnumerateObject())
        {
            var fields = KinematicTree.Fields(row.Value, "table." + row.Name, "flipA1", "flipA3", "flipA5");
            var branch = new Flips(ReadFlag("flipA1"), ReadFlag("flipA3"), ReadFlag("flipA5"));
            if (string.IsNullOrWhiteSpace(row.Name) || !byCode.TryAdd(row.Name, branch) || !byFlips.TryAdd(branch, row.Name))
                throw new McpException("Configuration codes and flip tuples must each be unique.");

            bool ReadFlag(string flag) => fields[flag].ValueKind is JsonValueKind.True or JsonValueKind.False
                ? fields[flag].GetBoolean() : throw new McpException($"'{flag}' must be an explicit boolean.");
        }
        if (code != null)
        {
            if (!byCode.TryGetValue(code, out flips))
                throw new McpException("Configuration code is absent from the controller table.");
        }
        else if (!byFlips.TryGetValue(flips!, out code))
            throw new McpException("Flip tuple is absent from the controller table.");

        return JsonSerializer.Serialize(new
        {
            schema = "mm.robot-controller-configuration/1", controller, code, flips
        }, JsonSerializerOptions.Web);
    }
}
