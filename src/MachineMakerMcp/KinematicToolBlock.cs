using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_tool_block", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Добавляет корпус и держатели ряда или сетки к definition.nodes токарного станка. " +
        "Возвращает definition для preview_machine_kinematics и create_kinematic_draft. " +
        "Может создать новый локальный OSD без CAD. Положение и ориентацию гнёзд задаёт пользователь.")]
    public static Task<string> GenerateToolBlock(
        [Description("Исходный объект definition с явными nodes.")] JsonElement definition,
        [Description("Блок {id,parent,origin?,rotation?,channel?,firstNumber?,grid,holders?,sockets?,selection?,body?,image?}. " +
            "origin и rotation — локальные XYZ на родительской плите, мм и градусы. grid={columns,rows?,origin?,columnStep?,rowStep?,rotation?}, " +
            "до 240 гнёзд, начало и шаги — в системе корпуса. Для ряда задайте только columns и columnStep. " +
            "rotation=[0,0,0] оставляет ось гнезда вдоль местной +Z, [0,90,0] направляет её вдоль +X. " +
            "channel по умолчанию берётся с оси выбора или ближайшей подвижной оси. Номера идут по строкам с firstNumber " +
            "или после максимального номера канала, обходя занятые и явно заданные. " +
            "holders={holderClass?,toolType?,applications?,xAxis?,yAxis?,zAxis?,spindleAxis?}, ссылки по ID. " +
            "sockets — переопределения {column,row?,id?,number?,offset?,rotation?,index?,...поля holders}; column и row с нуля. " +
            "Значение null у привязки оси снимает общую привязку для данного гнезда. " +
            "offset прибавляется в системе корпуса; заданные параметры назначения держателя заменяют общие holderClass/toolType/applications. " +
            "selection={axis,index} использует существующую родительскую ось с stations, index с нуля. " +
            "Без selection инструмент не задаёт позицию оси. spindleAxis допускает существующую независимую неиндексную вращательную ось в цепи родителей. " +
            "body={size,center?,color?} строит упрощённый параллелепипед, color — RGB от 0 до 1. " +
            "image={path,sha256} связывает готовый OSD в локальной системе корпуса. Выберите body, image или оставьте корпус без модели.")] JsonElement block,
        CancellationToken cancellationToken = default) => Run(cancellationToken, () =>
            Task.FromResult(KinematicToolBlock.Generate(definition, block, cancellationToken)));
}

internal static partial class KinematicToolBlock
{
    private const int MaximumSockets = 240;
    private static readonly string[] Assignment = ["holderClass", "toolType", "applications"];
    private static readonly string[] Axes = ["xAxis", "yAxis", "zAxis", "spindleAxis"];

    internal static object Generate(JsonElement definition, JsonElement block, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = KinematicTree.Parse(definition);
        var fields = KinematicTree.Fields(block, "block", "id", "parent", "origin", "rotation", "channel",
            "firstNumber", "grid", "holders", "sockets", "selection", "body", "image");
        string id = KinematicTree.ReadText(fields["id"], "block.id");
        KinematicTree.CheckId(id, "block.id");
        string parentId = KinematicTree.ReadText(fields["parent"], "block.parent");
        var byId = source.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        if (!byId.TryGetValue(parentId, out var parent) || parent.Kind is "tool" or "workpiece")
            throw Error("block.parent", "expected the ID of an existing base, plate or axis");
        var ancestors = new List<KinematicNode>();
        for (KinematicNode? node = parent; node != null; node = node.Parent is { } p ? byId[p] : null)
            ancestors.Add(node);

        var (selector, index) = Selection(fields["selection"], ancestors);
        int channel = Integer(fields["channel"], "block.channel", 0, int.MaxValue,
            selector?.Channel ?? ancestors.FirstOrDefault(node => node.IsMotion)?.Channel ?? 1);
        var usedNumbers = source.Nodes.Where(node => node.Kind == "tool" && node.Channel == channel)
            .Select(node => node.Number).ToHashSet();
        var grid = KinematicTree.Fields(fields["grid"], "block.grid", "columns", "rows", "origin",
            "columnStep", "rowStep", "rotation");
        int columns = Integer(grid["columns"], "block.grid.columns", 1, MaximumSockets);
        int rows = Integer(grid["rows"], "block.grid.rows", 1, MaximumSockets / columns, 1);
        double[] first = Vector(grid["origin"], "block.grid.origin");
        double[] columnStep = Vector(grid["columnStep"], "block.grid.columnStep");
        double[] rowStep = Vector(grid["rowStep"], "block.grid.rowStep");
        double[] rotation = Vector(grid["rotation"], "block.grid.rotation");
        if (columns > 1 && columnStep.All(value => value == 0))
            throw Error("block.grid.columnStep", "expected a nonzero step for multiple columns");
        if (rows > 1 && rowStep.All(value => value == 0))
            throw Error("block.grid.rowStep", "expected a nonzero step for multiple rows");

        Dictionary<string, JsonElement> defaults = Has(fields["holders"])
            ? KinematicTree.Fields(fields["holders"], "block.holders", [.. Assignment, .. Axes]) : [];
        var sockets = SocketOverrides(fields["sockets"], columns, rows, usedNumbers, out var reserved);
        long next = Has(fields["firstNumber"]) ? Integer(fields["firstNumber"], "block.firstNumber", 1, int.MaxValue)
            : (long)usedNumbers.Append(0).Max() + 1;

        var result = JsonNode.Parse(definition.GetRawText())!.AsObject();
        var nodes = result["nodes"]!.AsArray();
        var mount = new JsonObject
        {
            ["id"] = id, ["kind"] = "fixed", ["parent"] = parent.Id,
            ["origin"] = JsonSerializer.SerializeToNode(Vector(fields["origin"], "block.origin")),
            ["rotation"] = JsonSerializer.SerializeToNode(Vector(fields["rotation"], "block.rotation"))
        };
        bool generateBody = Has(fields["body"]);
        if (Has(fields["image"]))
        {
            if (generateBody) throw Error("block.image", "choose either image or body");
            var image = KinematicTree.ParseImage(fields["image"], "block.image");
            if (image.Frame != "local" || image.AllowEmptyAxis || !image.Path.EndsWith(".osd", StringComparison.OrdinalIgnoreCase))
                throw Error("block.image", "expected a nonempty local-frame OSD");
            mount["image"] = new JsonObject { ["path"] = image.Path, ["sha256"] = image.Sha256 };
        }
        nodes.Add(mount);

        var added = new List<string> { id };
        for (int row = 0; row < rows; row++)
        for (int column = 0; column < columns; column++)
        {
            string path = FormattableString.Invariant($"block.sockets[{row},{column}]");
            var socket = sockets.GetValueOrDefault((row, column));
            JsonElement Get(string key) => socket?.GetValueOrDefault(key) ?? default;
            int number;
            if (Has(Get("number"))) number = Get("number").GetInt32();
            else
            {
                while (next <= int.MaxValue && (usedNumbers.Contains((int)next) || reserved.Contains((int)next))) next++;
                if (next > int.MaxValue) throw Error(path + ".number", "no available positive tool number");
                number = (int)next++;
            }
            string socketId = KinematicTree.ReadText(Get("id"), path + ".id",
                FormattableString.Invariant($"{id}Socket{number}"));
            double[] offset = Vector(Get("offset"), path + ".offset");
            double[] position = [.. Enumerable.Range(0, 3).Select(i =>
                first[i] + column * columnStep[i] + row * rowStep[i] + offset[i])];
            if (position.Any(value => !float.IsFinite((float)value)))
                throw Error(path + ".offset", "socket position exceeds the MachineCore range");
            var tool = new JsonObject
            {
                ["id"] = socketId, ["kind"] = "tool", ["parent"] = id, ["channel"] = channel,
                ["number"] = number, ["origin"] = JsonSerializer.SerializeToNode(position),
                ["rotation"] = JsonSerializer.SerializeToNode(Vector(Get("rotation"), path + ".rotation", rotation))
            };
            if (selector != null)
            {
                tool["toolAxis"] = selector.Id;
                tool["toolAxisValue"] = Integer(Get("index"), path + ".index", 0, selector.Stations!.Value - 1, index);
            }
            else if (Has(Get("index"))) throw Error(path + ".index", "requires block.selection");

            bool overrideAssignment = Assignment.Any(key => Has(Get(key)));
            foreach (string key in Assignment)
                Copy(tool, key, overrideAssignment ? Get(key) : defaults.GetValueOrDefault(key));
            foreach (string key in Axes)
            {
                var axis = Has(Get(key)) ? Get(key) : defaults.GetValueOrDefault(key);
                if (!Has(axis) || axis.ValueKind == JsonValueKind.Null) continue;
                string axisId = KinematicTree.ReadText(axis, path + "." + key);
                if (key == "spindleAxis" && !ancestors.Any(node => node.Id == axisId && node.Kind == "rotary" &&
                    node.Control != "Indexed" && node.Drive == null))
                    throw Error(path + ".spindleAxis", "expected a non-indexed independent rotary ancestor");
                tool[key] = axisId;
            }
            nodes.Add(tool);
            added.Add(socketId);
        }

        var generated = JsonSerializer.SerializeToElement(result);
        _ = KinematicTree.ForPreview(generated);
        token.ThrowIfCancellationRequested();
        if (generateBody)
            generated = PublishBody(result, mount, id, fields["body"], token);
        return new { schema = "mm.tool-block/1", definition = generated, mount = id, added, generatedBody = generateBody };
    }

    private static (KinematicNode? Axis, int Index) Selection(JsonElement value, List<KinematicNode> ancestors)
    {
        if (!Has(value)) return (null, 0);
        var fields = KinematicTree.Fields(value, "block.selection", "axis", "index");
        string id = KinematicTree.ReadText(fields["axis"], "block.selection.axis");
        var axis = ancestors.FirstOrDefault(node => node.Id == id);
        if (axis is not { Kind: "rotary", Stations: int stations, Address: not null })
            throw Error("block.selection.axis", "expected an existing rotary ancestor with stations");
        return (axis, Integer(fields["index"], "block.selection.index", 0, stations - 1));
    }

    private static Dictionary<(int Row, int Column), Dictionary<string, JsonElement>> SocketOverrides(
        JsonElement value, int columns, int rows, HashSet<int> used, out HashSet<int> reserved)
    {
        var overrides = new Dictionary<(int Row, int Column), Dictionary<string, JsonElement>>();
        reserved = [];
        if (!Has(value)) return overrides;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > columns * rows)
            throw Error("block.sockets", "expected one array entry per overridden socket");
        int entry = 0;
        foreach (var item in value.EnumerateArray())
        {
            string path = $"block.sockets[{entry++}]";
            var fields = KinematicTree.Fields(item, path,
                ["column", "row", "id", "number", "offset", "rotation", "index", .. Assignment, .. Axes]);
            int column = Integer(fields["column"], path + ".column", 0, columns - 1);
            int row = Integer(fields["row"], path + ".row", 0, rows - 1, 0);
            if (!overrides.TryAdd((row, column), fields)) throw Error(path, "duplicate socket coordinates");
            if (!Has(fields["number"])) continue;
            int number = Integer(fields["number"], path + ".number", 1, int.MaxValue);
            if (used.Contains(number) || !reserved.Add(number))
                throw Error(path + ".number", "expected an unused positive tool number in this channel");
        }
        return overrides;
    }

    private static bool Has(JsonElement value) => value.ValueKind != JsonValueKind.Undefined;

    private static void Copy(JsonObject target, string field, JsonElement value)
    {
        if (Has(value)) target[field] = JsonNode.Parse(value.GetRawText());
    }

    private static int Integer(JsonElement value, string path, int minimum, int maximum, int? fallback = null)
    {
        if (!Has(value) && fallback.HasValue) return fallback.Value;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int parsed) &&
            parsed >= minimum && parsed <= maximum) return parsed;
        throw Error(path, $"expected an integer from {minimum} to {maximum}");
    }

    private static double[] Vector(JsonElement value, string path, double[]? fallback = null)
    {
        if (!Has(value)) return fallback ?? [0, 0, 0];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
            throw Error(path, "expected three finite numbers");
        return [KinematicSettings.Number(value[0], path + "[0]"), KinematicSettings.Number(value[1], path + "[1]"),
            KinematicSettings.Number(value[2], path + "[2]")];
    }

    private static McpException Error(string path, string message) => new($"KINEMATIC_TOOL_BLOCK {path}: {message}");
}
