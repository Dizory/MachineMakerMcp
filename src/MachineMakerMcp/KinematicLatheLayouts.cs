using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_lathe_layout", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Список семи токарно-фрезерных компоновок MM19 без параметров. С layout возвращает редактируемое " +
        "definition для preview_machine_kinematics и create_kinematic_draft. Справочные каркасы без файлов моделей.")]
    public static string GenerateLatheLayout(
        [Description("ID компоновки из списка.")] string? layout = null,
        [Description("Объект {name?,axes?,origins?,rotations?,turrets?,toolChange?}. Без layout вызов возвращает справку.")] JsonElement? settings = null) =>
        JsonSerializer.Serialize(KinematicLatheLayouts.Generate(layout, settings), JsonSerializerOptions.Web);
}

internal static partial class KinematicLatheLayouts
{
    private const string Prefix = "LatheMillingMachine_";
    private sealed record Layout(string Id, string Caption, bool HasY = false, bool HasQuill = false,
        bool HasSubSpindle = false, bool Dual = false);

    // The seven IDs are from GetTemplateTypes. Their attachment frames and
    // slide limits are declared in the corresponding MM19 TextAsset.
    private static readonly Layout[] Layouts =
    [
        new(Prefix + "ZX_Turret_B_Tailstock", "ZX-Turret B-Tailstock"),
        new(Prefix + "ZYX_Turret_B_Tailstock", "ZYX-Turret B-Tailstock", HasY: true),
        new(Prefix + "ZX_Turret_Mov_B_Tailstock", "ZX-Turret BL-Tailstock", HasQuill: true),
        new(Prefix + "ZYX_Turret_Mov_B_Tailstock", "ZYX-Turret BL-Tailstock", HasY: true, HasQuill: true),
        new(Prefix + "ZX_Turret_B_Counter_spindle", "ZX-Turret B-SubSpindle", HasSubSpindle: true),
        new(Prefix + "ZYX_Turret_B_Counter_spindle", "ZYX-Turret B-SubSpindle", HasY: true, HasSubSpindle: true),
        new(Prefix + "Dual_ZX_Turret_B_Sub_Spindle", "Dual ZX-Turret B-SubSpindle", HasSubSpindle: true, Dual: true)
    ];

    private static readonly object SettingsHelp = new
    {
        name = "Название станка. По умолчанию подпись компоновки.",
        axes = "По адресам осей. Поля min, max, home, design, direction, scale, control, increment, hasBrake. " +
            "Ходы линейных осей в мм, повороты в градусах, положения револьвера индексами с 0. Револьвер имеет ось +Z в системе своего крепления.",
        origins = "Локальные смещения [x,y,z] в мм по ID узлов за исключением Base. Уточняйте смещения перед привязкой моделей.",
        rotations = "Углы [rx,ry,rz] в градусах по ID неподвижных креплений. Здесь задаётся ориентация револьвера или патрона.",
        turrets = "По адресам T либо T1/T2. Поля stations (2–240, по умолчанию 12), radius (мм, по умолчанию 120).",
        toolChange = "Объект {positions:{адрес:значение},mode?,outputMode?}. По умолчанию позиции home и режим DoNotUse."
    };

    private static readonly string[] Notes =
    [
        "Каркас, положения разъёмов и заданные в штатных схемах ходы взяты из LatheMillingMachineExtensions MM19.",
        "Установлены редактируемые оси патронов, индексируемые гнёзда и связи субмашин. Неуказанные монтажные смещения равны нулю.",
        "Модели, геометрия патронов и кулачков, а также команды подхода, отвода и передачи заготовки задаются отдельно."
    ];

    internal static IEnumerable<string> Ids => Layouts.Select(layout => layout.Id);

    internal static object Generate(string? layoutId, JsonElement? settings)
    {
        const string schema = "mm.lathe-layout/1";
        if (layoutId == null)
        {
            if (settings.HasValue) throw new McpException("KINEMATIC_LATHE_LAYOUT: settings require a layout");
            return new { schema, layouts = Layouts, settings = SettingsHelp, notes = Notes };
        }

        var layout = Layouts.SingleOrDefault(item => item.Id == layoutId) ??
            throw new McpException("KINEMATIC_LATHE_LAYOUT: " + layoutId);
        var definition = BuildLayout(layout, settings);
        return new { schema, layout, definition, notes = Notes };
    }

    private static JsonElement BuildLayout(Layout layout, JsonElement? settings)
    {
        var fields = KinematicTree.Fields(settings ?? JsonSerializer.SerializeToElement(new { }), "settings",
            "name", "axes", "origins", "rotations", "turrets", "toolChange");
        string name = KinematicTree.ReadText(fields["name"], "settings.name", layout.Caption);
        var axes = Map(fields["axes"], "settings.axes");
        var origins = Map(fields["origins"], "settings.origins");
        var rotations = Map(fields["rotations"], "settings.rotations");
        var turrets = Map(fields["turrets"], "settings.turrets");
        var nodes = new JsonArray(new JsonObject { ["id"] = "Base", ["kind"] = "base" });
        var submachines = new JsonArray();
        var home = new JsonObject();

        AddTurret(layout.Dual ? "1" : "", 1, layout.Dual ? [-100, 0, 100] : [0, 0, 300]);
        if (layout.Dual) AddTurret("2", 2, [100, 0, -100]);
        AddMount("MainChuckMount", "Base", [0, 0, 0]);
        AddAxis("C", "MainChuckMount", "rotary", [0, 0, 1], 1, -180, 180);
        AddHolder("MainSpindle", "AxisC", "LeftLatheSpindle", 1);
        AddAxis("ZB", "Base", "linear", [0, 0, 1], 1);
        if (layout.HasQuill) AddAxis("L", "AxisZB", "linear", [0, 0, 1], 1, -5, 10);
        if (layout.HasSubSpindle)
        {
            AddMount("SubChuckMount", "AxisZB", layout.Dual ? [0, 0, 100] : [0, 0, -300],
                layout.Dual ? null : [180, 0, 0]);
            AddAxis("C2", "SubChuckMount", "rotary", [0, 0, 1], layout.Dual ? 2 : 1, -180, 180);
            AddHolder("SubSpindle", "AxisC2", "RightLatheSpindle", 2);
        }
        RejectUnknown(axes, "axes");
        RejectUnknown(origins, "origins");
        RejectUnknown(rotations, "rotations");
        RejectUnknown(turrets, "turrets");

        var toolChange = fields["toolChange"].ValueKind == JsonValueKind.Undefined
            ? JsonSerializer.SerializeToElement(new { positions = home, mode = "DoNotUse" })
            : fields["toolChange"];
        var definition = JsonSerializer.SerializeToElement(new { name, group = "MillTurn", nodes, submachines, toolChange });
        _ = KinematicTree.ForPreview(definition);
        return definition;

        void AddTurret(string suffix, int channel, double[] mountOrigin)
        {
            string x = "X" + suffix, y = "Y" + suffix, z = "Z" + suffix, t = "T" + suffix;
            string mount = "TurretMount" + suffix;
            string turret = "Axis" + t;
            AddAxis(z, "Base", "linear", [0, 0, 1], channel);
            if (layout.HasY) AddAxis(y, "Axis" + z, "linear", [0, 1, 0], channel);
            AddAxis(x, "Axis" + (layout.HasY ? y : z), "linear", [1, 0, 0], channel);
            AddMount(mount, "Axis" + x, mountOrigin);
            var options = KinematicTree.Fields(turrets.Remove(t, out var supplied) ? supplied :
                JsonSerializer.SerializeToElement(new { }), "settings.turrets." + t, "stations", "radius");
            int stations = options["stations"].ValueKind == JsonValueKind.Undefined ? 12 :
                options["stations"].ValueKind == JsonValueKind.Number &&
                options["stations"].TryGetInt32(out int count) && count is >= 2 and <= 240
                    ? count : throw new McpException("KINEMATIC_LATHE_LAYOUT_STATIONS: " + t);
            double radius = options["radius"].ValueKind == JsonValueKind.Undefined ? 120 :
                KinematicSettings.Number(options["radius"], "settings.turrets." + t + ".radius");
            if (radius < 0) throw new McpException("KINEMATIC_LATHE_LAYOUT_RADIUS: " + t);
            var axis = AddAxis(t, mount, "rotary", [0, 0, 1], channel, stations: stations, origin: [0, 0, 100]);
            double Read(string key, double fallback) => axis[key] is { } value
                ? KinematicSettings.Number(JsonSerializer.SerializeToElement(value), "settings.axes." + t + "." + key)
                : fallback;
            double design = Read("design", 0);
            double step = Read("scale", 1) * 360d / stations;

            string Tool(int number) => suffix == "" ? "Tool" + number : "Turret" + suffix + "Tool" + number;
            for (int index = 0; index < stations; index++)
            {
                double angle = (design - index) * step;
                var (sin, cos) = Math.SinCos(angle * (Math.PI / 180d));
                var tool = AddNode(Tool(index + 1), turret, "tool", [-radius * cos, -radius * sin, 0]);
                tool["rotation"] = Vector([0, 0, angle]);
                tool["number"] = index + 1;
                tool["channel"] = channel;
                tool["toolAxis"] = turret;
                tool["toolAxisValue"] = index;
                tool["xAxis"] = "Axis" + x;
                if (layout.HasY) tool["yAxis"] = "Axis" + y;
                tool["zAxis"] = "Axis" + z;
            }

            string label = layout.Dual ? "_Turret" + suffix : "";
            string? yAxis = layout.HasY ? "Axis" + y : null;
            AddSubmachine(layout.HasSubSpindle ? "CounterSpindle_Main" + label : "Main",
                Tool(1), "MainSpindle", "Base", channel, "Axis" + z, "Axis" + x, yAxis, turret);
            if (!layout.HasSubSpindle) return;
            AddSubmachine("CounterSpindle_Sub" + label, Tool(1), "SubSpindle", "AxisZB",
                channel, "Axis" + z, "Axis" + x, yAxis, turret);
            AddSubmachine("CounterSpindle_MainToSub" + label, "SubSpindle", "MainSpindle", "Base", channel, "AxisZB");
            AddSubmachine("CounterSpindle_SubToMain" + label, "MainSpindle", "SubSpindle", "AxisZB", channel, "AxisZB");
        }

        JsonObject AddAxis(string address, string parent, string kind, double[] direction, int channel,
            int min = -1000, int max = 1000, int? stations = null, double[]? origin = null)
        {
            var node = AddNode("Axis" + address, parent, kind, origin);
            node["address"] = address;
            node["direction"] = Vector(direction);
            node["channel"] = channel;
            if (stations.HasValue) node["stations"] = stations.Value;
            else
            {
                node["min"] = min;
                node["max"] = max;
            }
            if (axes.Remove(address, out var changes))
                foreach (var (key, value) in KinematicTree.Fields(changes, "settings.axes." + address,
                    stations.HasValue ? ["home", "design", "scale", "control", "increment", "hasBrake"] :
                    ["min", "max", "home", "design", "direction", "scale", "control", "increment", "hasBrake"]))
                    if (value.ValueKind != JsonValueKind.Undefined)
                        node[key] = JsonNode.Parse(value.GetRawText());
            home[address] = node["home"]?.DeepClone() ?? JsonValue.Create(0);
            return node;
        }

        void AddMount(string id, string parent, double[] origin, double[]? rotation = null)
        {
            var node = AddNode(id, parent, "fixed", origin);
            if (rotations.Remove(id, out var supplied)) node["rotation"] = JsonNode.Parse(supplied.GetRawText());
            else if (rotation != null) node["rotation"] = Vector(rotation);
        }

        void AddHolder(string id, string spindle, string type, int number)
        {
            var node = AddNode(id, spindle, "workpiece");
            node["number"] = number;
            node["spindleAxis"] = spindle;
            node["holderType"] = type;
        }

        JsonObject AddNode(string id, string parent, string kind, double[]? origin = null)
        {
            var node = new JsonObject { ["id"] = id, ["parent"] = parent, ["kind"] = kind };
            if (origins.Remove(id, out var supplied)) node["origin"] = JsonNode.Parse(supplied.GetRawText());
            else if (origin != null) node["origin"] = Vector(origin);
            nodes.Add(node);
            return node;
        }

        void AddSubmachine(string id, string tool, string workpiece, string datum, int channel,
            string z, string? x = null, string? y = null, string? turret = null)
        {
            var item = new JsonObject { ["id"] = id, ["toolNode"] = tool, ["workpieceNode"] = workpiece,
                ["originG54BaseNode"] = datum, ["channel"] = channel, ["zAxis"] = z };
            if (x != null) item["xAxis"] = x;
            if (y != null) item["yAxis"] = y;
            if (turret != null) item["toolAxis"] = turret;
            submachines.Add(item);
        }
    }

    private static JsonNode? Vector(double[] values) => JsonSerializer.SerializeToNode(values);

    private static Dictionary<string, JsonElement> Map(JsonElement input, string path)
    {
        var items = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (input.ValueKind == JsonValueKind.Undefined) return items;
        if (input.ValueKind != JsonValueKind.Object) throw new McpException("KINEMATIC_LATHE_LAYOUT_SETTINGS: " + path);
        foreach (var field in input.EnumerateObject())
            if (!items.TryAdd(field.Name, field.Value))
                throw new McpException("KINEMATIC_LATHE_LAYOUT_SETTINGS: " + path + "." + field.Name);
        return items;
    }

    private static void RejectUnknown(Dictionary<string, JsonElement> entries, string property)
    {
        if (entries.Count > 0) throw new McpException("KINEMATIC_LATHE_LAYOUT_SETTINGS: settings." + property + "." + entries.Keys.First());
    }
}
