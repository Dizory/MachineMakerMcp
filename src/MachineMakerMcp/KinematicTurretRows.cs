using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_turret_rows", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Добавляет или заменяет 1–4 ряда гнёзд индексной оси в definition.nodes. Принимает definition из generate_lathe_layout или draftArguments.definition из generate_lathe_geometry. Возвращает definition для preview_machine_kinematics и create_kinematic_draft.")]
    public static string GenerateTurretRows(
        [Description("Исходный объект definition.")] JsonElement definition,
        [Description("ID существующего rotary-узла с stations.")] string turretAxis,
        [Description("Массив рядов {count,diameter,overhang?,horizontalDelta?,startOffsetAngle?,invertOrder?,evenConnectorsOffset?,firstAxisValue?,holderClass?,toolType?,applications?,rotation?,sockets?}. Размеры в мм, углы в градусах. sockets — массив переопределений первых гнёзд {id?,number?,axisValue?,holderClass?,toolType?,applications?,rotation?}. rotation — фиксированные XYZ в локальной системе гнезда.")] JsonElement rows,
        [Description("Первый номер инструмента. По умолчанию минимальный положительный номер заменяемых гнёзд либо следующий номер после максимального в канале.")] int? firstNumber = null,
        [Description("Привязки подач {xAxis?,yAxis?,zAxis?} по ID линейных узлов. При замене пропущенные привязки наследуются от гнезда с тем же номером, для новых номеров — из общих привязок заменяемых гнёзд.")] JsonElement? feedAxes = null,
        [Description("PerRow по умолчанию: каждый ряд использует индексы с 0. Continuous: индексы идут сквозь все ряды, как в MM19. firstAxisValue и axisValue переопределяют эти индексы.")] string indexing = "PerRow",
        [Description("true заменяет прямые индексируемые гнёзда указанного револьвера в его канале. Совпадающие номера наследуют ID и настройки держателей. Если не заданы startOffsetAngle и invertOrder, угол при замене вычисляется по индексу и шкале оси. Ссылки должны оставаться действительными.")] bool replaceExisting = false) =>
        JsonSerializer.Serialize(KinematicTurretRows.Generate(definition, turretAxis, rows, firstNumber, feedAxes, indexing,
            replaceExisting),
            JsonSerializerOptions.Web);
}

internal static class KinematicTurretRows
{
    private static readonly string[] HolderFields = ["holderClass", "toolType", "applications"];
    private static readonly string[] FeedFields = ["xAxis", "yAxis", "zAxis"];

    internal static object Generate(JsonElement definition, string turretAxis, JsonElement rows,
        int? firstNumber, JsonElement? feedAxes, string indexing, bool replaceExisting = false)
    {
        var tree = KinematicTree.Parse(definition);
        var axis = tree.Nodes.SingleOrDefault(node => node.Id == turretAxis);
        if (axis is not { Kind: "rotary", Stations: int stations, Address: not null })
            throw Error("turretAxis", "expected the ID of an existing rotary node with stations");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() is < 1 or > 4)
            throw Error("rows", "expected one to four rows");

        if (indexing is not ("PerRow" or "Continuous"))
            throw Error("indexing", "expected PerRow or Continuous");

        Dictionary<string, JsonElement> feeds = feedAxes.HasValue ? KinematicTree.Fields(feedAxes.Value, "feedAxes", FeedFields) : [];
        var channelTools = tree.Nodes.Where(node => node.Kind == "tool" && node.Channel == axis.Channel);
        var oldSockets = channelTools.Where(node => replaceExisting && node.Parent == axis.Id &&
            node.ToolAxis == axis.Id && node.ToolAxisValue.HasValue)
            .ToDictionary(node => node.Id, StringComparer.OrdinalIgnoreCase);
        var numbers = channelTools.Where(node => !oldSockets.ContainsKey(node.Id)).Select(node => node.Number).ToHashSet();
        var result = JsonNode.Parse(definition.GetRawText())!.AsObject();
        var nodes = result["nodes"]!.AsArray();
        var previous = RemoveSockets(nodes, oldSockets);
        var commonFeeds = new Dictionary<string, string>();
        foreach (string field in FeedFields)
        {
            var links = oldSockets.Values.Select(node => node.FeedAxes.GetValueOrDefault(field)).Distinct().ToArray();
            if (links is [string link]) commonFeeds.Add(field, link);
        }

        long nextNumber = firstNumber ?? (previous.Count > 0 ? previous.Keys.Min() : (long)numbers.Append(0).Max() + 1);
        if (nextNumber <= 0) throw Error("firstNumber", "expected a positive tool number");
        var reserved = new HashSet<int>();
        foreach (var row in rows.EnumerateArray())
            if (row.ValueKind == JsonValueKind.Object && row.TryGetProperty("sockets", out var items) &&
                items.ValueKind == JsonValueKind.Array && items.GetArrayLength() <= stations)
                foreach (var item in items.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("number", out var n) &&
                        n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out int explicitNumber))
                        reserved.Add(explicitNumber);

        var basis = KinematicXml.Basis(axis);
        var added = new List<string>();
        int rowIndex = 0;
        foreach (var row in rows.EnumerateArray())
        {
            string path = $"rows[{rowIndex++}]";
            var fields = KinematicTree.Fields(row, path,
                ["count", "diameter", "overhang", "horizontalDelta", "startOffsetAngle", "invertOrder",
                 "evenConnectorsOffset", "firstAxisValue", "rotation", "sockets", .. HolderFields]);
            int count = Integer(fields["count"], path + ".count");
            if (count < 1 || count > stations)
                throw Error(path + ".count", "expected 1 through the number of axis stations");
            double radius = Number(fields["diameter"], path + ".diameter") / 2;
            double overhang = Number(fields["overhang"], path + ".overhang", 0);
            double horizontal = Number(fields["horizontalDelta"], path + ".horizontalDelta", 0);
            double start = Number(fields["startOffsetAngle"], path + ".startOffsetAngle", 0);
            double evenOffset = Number(fields["evenConnectorsOffset"], path + ".evenConnectorsOffset", 0);
            if (radius < 0 || radius + evenOffset < 0)
                throw Error(path, "radius and adjusted even-socket radius must be nonnegative");
            double pitch = 360d / count * (Flag(fields["invertOrder"], path + ".invertOrder") ? -1 : 1);
            int firstIndex = Integer(fields["firstAxisValue"], path + ".firstAxisValue", indexing == "Continuous" ? added.Count : 0);
            var rowRotation = Rotation(fields["rotation"], path + ".rotation", [0, 0, 0]);
            var sockets = fields["sockets"];
            if (sockets.ValueKind != JsonValueKind.Undefined &&
                (sockets.ValueKind != JsonValueKind.Array || sockets.GetArrayLength() > count))
                throw Error(path + ".sockets", "expected an array with no more entries than count");

            for (int i = 0; i < count; i++)
            {
                string socketPath = $"{path}.sockets[{i}]";
                var spec = sockets.ValueKind == JsonValueKind.Array && i < sockets.GetArrayLength()
                    ? sockets[i] : default;
                var socket = spec.ValueKind == JsonValueKind.Undefined
                    ? new Dictionary<string, JsonElement>()
                    : KinematicTree.Fields(spec, socketPath,
                        ["id", "number", "axisValue", "rotation", .. HolderFields]);

                var numberField = socket.GetValueOrDefault("number");
                while (nextNumber <= int.MaxValue && (reserved.Contains((int)nextNumber) || numbers.Contains((int)nextNumber)))
                    nextNumber++;
                long number = numberField.ValueKind == JsonValueKind.Undefined ? nextNumber++ :
                    Integer(numberField, socketPath + ".number");
                if (number is < 1 or > int.MaxValue || !numbers.Add((int)number))
                    throw Error(socketPath + ".number", "expected an unused positive tool number in this channel");
                var axisValueField = socket.GetValueOrDefault("axisValue");
                long axisValue = axisValueField.ValueKind == JsonValueKind.Undefined ? (long)firstIndex + i :
                    Integer(axisValueField, socketPath + ".axisValue");
                if (axisValue < 0 || axisValue >= stations)
                    throw Error(socketPath + ".axisValue", "expected a valid station index for the turret axis");

                var prior = previous.GetValueOrDefault((int)number);
                string id = KinematicTree.ReadText(socket.GetValueOrDefault("id"), socketPath + ".id",
                    prior?["id"]?.GetValue<string>() ?? FormattableString.Invariant($"{axis.Id}Socket{number}"));
                if (oldSockets.TryGetValue(id, out var oldSocket) && oldSocket.Number != number)
                    throw Error(socketPath + ".id", $"'{id}' belongs to existing tool number {oldSocket.Number}");
                // MM19 rotates the mapped legacy translation (-radius, horizontalDelta, overhang).
                // A replacement row can occupy only a subset of the existing stations.
                // Turn each selected socket back by the actual indexed displacement.
                double angle = replaceExisting && fields["startOffsetAngle"].ValueKind == JsonValueKind.Undefined &&
                    fields["invertOrder"].ValueKind == JsonValueKind.Undefined
                    ? -axis.Displacement(axisValue) : Math.IEEERemainder(start, 360) + i * pitch;
                double x = -(radius + (i % 2 == 1 ? evenOffset : 0));
                var ringFrame = KinematicPoses.Multiply(basis, Orientation([0, 0, angle]));
                var local = Rotation(socket.GetValueOrDefault("rotation"), socketPath + ".rotation", rowRotation);
                var toolFrame = KinematicPoses.Multiply(ringFrame, Orientation(local));
                var origin = new[]
                {
                    ringFrame[0] * x + ringFrame[1] * horizontal + ringFrame[2] * overhang,
                    ringFrame[4] * x + ringFrame[5] * horizontal + ringFrame[6] * overhang,
                    ringFrame[8] * x + ringFrame[9] * horizontal + ringFrame[10] * overhang
                };
                var tool = prior ?? new JsonObject();
                tool["id"] = id;
                tool["parent"] = axis.Id;
                tool["kind"] = "tool";
                tool["number"] = (int)number;
                tool["channel"] = axis.Channel;
                tool["toolAxis"] = axis.Id;
                tool["toolAxisValue"] = (int)axisValue;
                tool["origin"] = JsonSerializer.SerializeToNode(origin);
                tool["rotation"] = JsonSerializer.SerializeToNode(Euler(toolFrame));
                if (HolderFields.Any(field => socket.GetValueOrDefault(field).ValueKind != JsonValueKind.Undefined ||
                    fields[field].ValueKind != JsonValueKind.Undefined))
                {
                    // The holder class, tool type and applications must describe a compatible set.
                    foreach (string field in HolderFields)
                    {
                        tool.Remove(field);
                        var value = socket.GetValueOrDefault(field);
                        if (value.ValueKind == JsonValueKind.Undefined) value = fields[field];
                        Copy(tool, field, value);
                    }
                }
                if (prior == null)
                    foreach (var (field, link) in commonFeeds) tool[field] = link;
                foreach (var (field, value) in feeds) Copy(tool, field, value);
                nodes.Add(tool);
                added.Add(id);
            }
        }

        var generated = JsonSerializer.SerializeToElement(result);
        _ = KinematicTree.ForPreview(generated);
        return new { schema = "mm.turret-rows/1", definition = generated, added };
    }

    private static Dictionary<int, JsonObject> RemoveSockets(JsonArray nodes,
        IReadOnlyDictionary<string, KinematicNode> oldSockets)
    {
        var previous = new Dictionary<int, JsonObject>();
        if (oldSockets.Count == 0) return previous;

        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            var node = nodes[i]!.AsObject();
            if (!oldSockets.TryGetValue(node["id"]!.GetValue<string>(), out var oldSocket)) continue;
            if (oldSocket.Number > 0 && !previous.TryAdd(oldSocket.Number, node))
                throw Error("replaceExisting", $"multiple existing sockets use tool number {oldSocket.Number}");
            nodes.RemoveAt(i);
        }
        return previous;
    }

    private static void Copy(JsonObject target, string field, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Undefined)
            target[field] = JsonNode.Parse(value.GetRawText());
    }

    private static double[] Orientation(double[] angles) =>
        KinematicPoses.Orientation(new KinematicNode("", null, "fixed", [0, 0, 0], [0, 0, 1],
            null, 0, 0, 0, 0, "CNC", 0, 0, null) { Rotation = angles });

    private static double[] Euler(double[] matrix)
    {
        double cosY = double.Hypot(matrix[0], matrix[4]);
        double x = cosY > 1e-12 ? Math.Atan2(matrix[9], matrix[10]) : Math.Atan2(-matrix[6], matrix[5]);
        double y = Math.Atan2(-matrix[8], cosY);
        double z = cosY > 1e-12 ? Math.Atan2(matrix[4], matrix[0]) : 0;
        return [x * (180 / Math.PI), y * (180 / Math.PI), z * (180 / Math.PI)];
    }

    private static double[] Rotation(JsonElement value, string path, double[] fallback)
    {
        if (value.ValueKind == JsonValueKind.Undefined) return fallback;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
            throw Error(path, "expected three XYZ angles");
        return [Number(value[0], path), Number(value[1], path), Number(value[2], path)];
    }

    private static double Number(JsonElement value, string path, double? fallback = null)
    {
        if (value.ValueKind == JsonValueKind.Undefined && fallback.HasValue) return fallback.Value;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) &&
            float.IsFinite((float)number)) return number;
        throw Error(path, "expected a finite number in the MachineCore range");
    }

    private static int Integer(JsonElement value, string path, int? fallback = null)
    {
        if (value.ValueKind == JsonValueKind.Undefined && fallback.HasValue) return fallback.Value;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)) return number;
        throw Error(path, "expected an integer");
    }

    private static bool Flag(JsonElement value, string path) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.False => false,
        JsonValueKind.True => true,
        _ => throw Error(path, "expected a Boolean")
    };

    private static McpException Error(string path, string message) => new($"KINEMATIC_TURRET_ROWS {path}: {message}");
}
