using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    internal const string SplitEditorWarning = "В MM19 явное дерево может открыться в режиме Milling. " +
        "При сохранении могут исчезнуть SubMachinesList и исходная группа LatheMilling. " +
        "Редактируйте копию. Для переноса параметров осей в исходную схему используйте transfer_editor_axis_edits. " +
        "Для раздельной головки используйте create_mma_project с splitSwissGraph и includeScheme. " +
        "Для одновременной правки B1 и B2 откройте editorProject.path из prepare_archive_editor_roundtrip. " +
        "Перенос правок из XML выполняет merge_archive_editor_roundtrip.";

    [McpServerTool(Name = "generate_split_swiss_layout", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Генерирует явную двухканальную Swiss-компоновку по мотивам Type A (X2 - Y). " +
        "Режим independent создаёт отдельные управляемые B1 и B2. В manual прямая часть неподвижна, обратная имеет ручную B 0–90°. " +
        "Готовое definition подходит для preview_machine_kinematics, create_kinematic_draft и create_swiss_editor_project. Совместимость с конкретной CAM не проверена.")]
    public static string GenerateSplitSwissLayout(
        [Description("Объект {name?,mode?,axes?,direct?,reverse?}. " +
            "axes по адресам: {min?,max?,home?,design?}. " +
            "direct и reverse: {origin?,rotation?,image?,sockets?}. " +
            "Гнездо: {id,number,origin?,rotation?,holderClass?,toolType?,applications?}. " +
            "Смещения в мм, углы в градусах, image задаёт локальный OSD с SHA-256.")]
        JsonElement? settings = null) =>
        JsonSerializer.Serialize(KinematicSplitSwiss.Generate(settings), JsonSerializerOptions.Web);
}

internal static class KinematicSplitSwiss
{
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });

    internal static object Generate(JsonElement? settings)
    {
        var input = KinematicTree.Fields(settings ?? Empty, "settings", "name", "mode", "axes", "direct", "reverse");
        string name = KinematicTree.ReadText(input["name"], "settings.name", "Swiss Type A split head");
        string mode = KinematicTree.ReadText(input["mode"], "settings.mode", "independent");
        if (mode is not ("independent" or "manual")) throw Error("mode must be independent or manual");
        bool independent = mode == "independent";

        string[] addresses = independent
            ? ["X1", "Y1", "Z1", "C1", "X2", "Z2", "C2", "B1", "B2"]
            : ["X1", "Y1", "Z1", "C1", "X2", "Z2", "C2", "B"];
        var axes = KinematicTree.Fields(input["axes"].ValueKind == JsonValueKind.Undefined ? Empty : input["axes"],
            "settings.axes", addresses);
        var nodes = new JsonArray(new JsonObject { ["id"] = "Base", ["kind"] = "base" });
        var submachines = new JsonArray();

        Axis("Z1", "Base", "linear", [0, 0, -1], 1, -250, 250);
        Axis("C1", "AxisZ1", "rotary", [0, 0, 1], 1, -180, 180);
        Spindle("MainSpindle", "AxisC1", 1, "LeftLatheSpindle");
        Axis("Y1", "Base", "linear", [0, 1, 0], 1, -100, 100);
        Axis("X1", "AxisY1", "linear", [1, 0, 0], 1, -100, 100);
        Axis("X2", "Base", "linear", [0, 1, 0], 2, -100, 100);
        Axis("Z2", "AxisX2", "linear", [0, 0, -1], 2, -250, 250);
        var oppositeSpindle = Axis("C2", "AxisZ2", "rotary", [0, 0, 1], 2, -180, 180);
        oppositeSpindle["scale"] = -1;
        oppositeSpindle["origin"] = Vector([0, 0, 300]);
        Spindle("SubSpindle", "AxisC2", 2, "RightLatheSpindle")["rotation"] = Vector([180, 0, 0]);
        Add("SplitHead", "AxisX1", "fixed");

        var direct = Group(input["direct"], "direct", "DirectHead", 1, "MainSpindle", "AxisZ1",
            independent ? "B1" : null, [0, 0, 0], [0, -25, 0], 11);
        var reverse = Group(input["reverse"], "reverse", "ReverseHead", 2, "SubSpindle", "AxisZ2",
            independent ? "B2" : "B", [180, 0, 0], [0, 25, 0], 21);

        var definition = JsonSerializer.SerializeToElement(new { name, group = "Swiss", nodes, submachines });
        _ = KinematicTree.ForPreview(definition);
        return new
        {
            schema = "mm.split-swiss-layout/1", mode, nativeSwissTemplate = false, camVerified = false,
            editorWarning = OsdTools.SplitEditorWarning, toolGroups = new { direct, reverse }, definition, draftArguments = new { definition }
        };

        object Group(JsonElement value, string key, string id, int channel, string spindle, string z,
            string? tilt, double[] rotation, double[] origin, int firstNumber)
        {
            string path = "settings." + key;
            var config = KinematicTree.Fields(value.ValueKind == JsonValueKind.Undefined ? Empty : value, path,
                "origin", "rotation", "image", "sockets");
            var frame = Add(id, "SplitHead", "fixed");
            frame["origin"] = Vector(origin);
            frame["rotation"] = Vector(rotation);
            Copy(frame, config, "origin", "rotation");
            string carrier = id;
            if (tilt != null)
            {
                carrier = "Axis" + tilt;
                var pivot = Axis(tilt, id, "rotary", [1, 0, 0], channel, independent ? -90 : 0, 90);
                if (!independent) pivot["control"] = "Manual";
                Copy(pivot, config, "image");
            }
            else Copy(frame, config, "image");

            var sockets = config["sockets"];
            if (sockets.ValueKind == JsonValueKind.Undefined)
                sockets = JsonSerializer.SerializeToElement(new[]
                {
                    new { id = id + "Tool1", number = firstNumber, origin = new[] { 0, 0, 20 } },
                    new { id = id + "Tool2", number = firstNumber + 1, origin = new[] { 0, 20, 20 } }
                });
            if (sockets.ValueKind != JsonValueKind.Array || sockets.GetArrayLength() is < 1 or > 32)
                throw Error(path + ".sockets requires 1–32 entries");
            var tools = new List<string>();
            var numbers = new HashSet<int>();
            foreach (var socket in sockets.EnumerateArray())
            {
                var fields = KinematicTree.Fields(socket, path + ".socket", "id", "number", "origin", "rotation",
                    "holderClass", "toolType", "applications");
                string toolId = KinematicTree.ReadText(fields["id"], path + ".socket.id");
                var number = fields["number"];
                if (number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out int n) || n <= 0 || !numbers.Add(n))
                    throw Error(path + ".socket.number must be positive and unique in the channel");
                var tool = Add(toolId, carrier, "tool");
                tool["channel"] = channel;
                tool["number"] = n;
                tool["xAxis"] = "AxisX1";
                tool["yAxis"] = "AxisY1";
                tool["zAxis"] = z;
                Copy(tool, fields, "origin", "rotation", "holderClass", "toolType", "applications");
                tools.Add(toolId);
                var setup = new JsonObject
                {
                    ["id"] = "Setup_" + toolId, ["channel"] = channel,
                    ["toolNode"] = toolId, ["workpieceNode"] = spindle,
                    ["xAxis"] = "AxisX1", ["yAxis"] = "AxisY1", ["zAxis"] = z,
                    ["originG54BaseNode"] = z
                };
                if (independent)
                {
                    setup["type"] = "SubMachine5x";
                    setup["r1Axis"] = carrier;
                    setup["r2Axis"] = "AxisC" + channel;
                }
                submachines.Add(setup);
            }
            return new { frame = id, carrier, tilt, channel, workpiece = spindle, tools };
        }

        JsonObject Axis(string address, string parent, string kind, double[] direction, int channel, double min, double max)
        {
            var node = Add("Axis" + address, parent, kind);
            node["address"] = address;
            node["direction"] = Vector(direction);
            node["channel"] = channel;
            node["min"] = min;
            node["max"] = max;
            if (axes[address].ValueKind == JsonValueKind.Undefined) return node;
            var fields = KinematicTree.Fields(axes[address], "settings.axes." + address, address == "B"
                ? ["home", "design"] : ["min", "max", "home", "design"]);
            Copy(node, fields, "min", "max", "home", "design");
            return node;
        }

        JsonObject Spindle(string id, string parent, int channel, string holderType)
        {
            var spindle = Add(id, parent, "workpiece");
            spindle["channel"] = channel;
            spindle["number"] = channel;
            spindle["spindleAxis"] = parent;
            spindle["holderType"] = holderType;
            return spindle;
        }

        JsonObject Add(string id, string parent, string kind)
        {
            var node = new JsonObject { ["id"] = id, ["parent"] = parent, ["kind"] = kind };
            nodes.Add(node);
            return node;
        }
    }

    private static JsonNode? Vector(double[] values) => JsonSerializer.SerializeToNode(values);

    private static void Copy(JsonObject target, Dictionary<string, JsonElement> fields, params string[] keys)
    {
        foreach (string key in keys)
            if (fields.TryGetValue(key, out var value) && value.ValueKind != JsonValueKind.Undefined)
                target[key] = JsonNode.Parse(value.GetRawText());
    }

    private static McpException Error(string message) => new("KINEMATIC_SPLIT_SWISS: " + message);
}
