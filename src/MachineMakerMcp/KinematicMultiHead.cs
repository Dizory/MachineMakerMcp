using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_multi_head", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Добавить составную инструментальную головку к существующему definition.nodes. " +
        "Возвращает definition для preview_machine_kinematics и create_kinematic_draft.")]
    public static Task<string> GenerateMultiHead(
        [Description("Исходное definition с явными nodes.")] JsonElement definition,
        [Description("Головка {id,parent,origin?,rotation?,channel?,image?,body?,removable?,native?,modules}. " +
            "removable:true добавляет селектор со съёмной головкой и пустым вариантом. " +
            "native:true включает съёмный профиль MultiToolHead со штатной структурой. " +
            "Модуль {id,origin?,rotation?,channel?,image?,body?,tilt?,sockets}. " +
            "tilt={id,address,direction,min,max,home?,design?,control?,increment?,hasBrake?}, по умолчанию Manual. " +
            "Без tilt модуль неподвижен. origin и rotation модуля задают систему его шарнира. " +
            "Гнездо {id,number,origin?,rotation?,channel?,holderClass?,toolType?,applications?,xAxis?,yAxis?,zAxis?,spindleAxis?}. " +
            "XYZ в мм, углы в градусах. image={path,sha256} для локального OSD либо body={size,center?,color?} для упрощённого корпуса.")]
        JsonElement head, CancellationToken cancellationToken = default) =>
        Run(cancellationToken, () => Task.FromResult(KinematicMultiHead.Generate(definition, head, cancellationToken)));
}

internal static partial class KinematicMultiHead
{
    internal static object Generate(JsonElement definition, JsonElement head, CancellationToken token, bool generateBodies = true)
    {
        token.ThrowIfCancellationRequested();
        var tree = KinematicTree.Parse(definition);
        var input = KinematicTree.Fields(head, "head", "id", "parent", "origin", "rotation", "channel", "body", "image",
            "removable", "native", "modules");
        string id = KinematicTree.ReadText(input["id"], "head.id");
        string parent = KinematicTree.ReadText(input["parent"], "head.parent");
        var byId = tree.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        if (!byId.TryGetValue(parent, out var owner) || owner.Kind is "tool" or "workpiece" || tree.Equipment.IsInactive(parent))
            throw Error("head.parent", "expected an active base, fixed node or axis ID");
        int channel = 1;
        for (KinematicNode? current = owner; current != null; current = current.Parent is { } p ? byId[p] : null)
        {
            if (!current.IsMotion) continue;
            channel = current.Channel;
            break;
        }
        channel = ReadInt(input["channel"], "head.channel", 0, channel);

        var result = JsonNode.Parse(definition.GetRawText())!.AsObject();
        var nodes = result["nodes"]!.AsArray();
        var numbers = tree.Nodes.Where(node => node.Kind == "tool").Select(node => (node.Channel, node.Number)).ToHashSet();
        var added = new List<string>();
        var bodies = new List<Body>();
        bool Flag(string key) => input[key].ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.False => false,
            JsonValueKind.True => true,
            _ => throw Error("head." + key, "expected a Boolean")
        };
        bool native = Flag("native"), removable = Flag("removable") || native;
        string mountId = removable ? id + "Mount" : id;
        var mount = Add(mountId, "fixed", parent);
        var headBody = mount;
        if (removable)
        {
            headBody = Add(id, "fixed", mountId);
            if (!result.ContainsKey("equipment")) result["equipment"] = new JsonArray();
            result["equipment"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
            {
                connector = mountId, selector = id + "Selector", emptyNode = id + "Empty",
                branches = new[] { id }, activeNode = id, mechanism = native ? "MultiToolHead" : "MachineEquipment"
            }));
        }
        ApplyFrame(mount, input, "head", bodies, headBody);
        // The mechanism constructor already owns the base. The child loader creates
        // a MultiToolBlockNode when it encounters the marker below that base.
        string blockId = native ? id + "Block" : id;
        var toolBlock = native ? Add(blockId, "fixed", id) : headBody;
        toolBlock["multiToolBlock"] = true;

        int moduleIndex = 0;
        foreach (var module in Items(input["modules"], "head.modules"))
        {
            token.ThrowIfCancellationRequested();
            string path = $"head.modules[{moduleIndex++}]";
            var fields = KinematicTree.Fields(module, path, "id", "origin", "rotation", "channel", "body", "image", "tilt", "sockets");
            string moduleId = KinematicTree.ReadText(fields["id"], path + ".id");
            int moduleChannel = ReadInt(fields["channel"], path + ".channel", 0, channel);
            var frame = Add(moduleId, "fixed", blockId);
            frame["toolBlock"] = true;
            string socketParent = moduleId;
            JsonObject carrier = frame;
            if (Present(fields["tilt"]))
            {
                string tiltPath = path + ".tilt";
                var tilt = KinematicTree.Fields(fields["tilt"], tiltPath,
                    "id", "address", "direction", "min", "max", "home", "design", "control", "increment", "hasBrake");
                socketParent = KinematicTree.ReadText(tilt["id"], tiltPath + ".id");
                carrier = Add(socketParent, "rotary", moduleId);
                Copy(carrier, tilt, "address", "direction", "min", "max", "home", "design", "increment", "hasBrake");
                carrier["control"] = KinematicTree.ReadText(tilt["control"], tiltPath + ".control", "Manual");
                carrier["channel"] = moduleChannel;
            }
            ApplyFrame(frame, fields, path, bodies, carrier);

            int socketIndex = 0;
            foreach (var socket in Items(fields["sockets"], path + ".sockets"))
            {
                token.ThrowIfCancellationRequested();
                string socketPath = $"{path}.sockets[{socketIndex++}]";
                var slot = KinematicTree.Fields(socket, socketPath, "id", "number", "origin", "rotation", "channel",
                    "holderClass", "toolType", "applications", "xAxis", "yAxis", "zAxis", "spindleAxis");
                string socketId = KinematicTree.ReadText(slot["id"], socketPath + ".id");
                int socketChannel = ReadInt(slot["channel"], socketPath + ".channel", 0, moduleChannel);
                int number = ReadInt(slot["number"], socketPath + ".number", 1);
                if (!numbers.Add((socketChannel, number)))
                    throw Error(socketPath + ".number", "expected an unused positive tool number in this channel");
                var tool = Add(socketId, "tool", socketParent);
                tool["channel"] = socketChannel;
                tool["number"] = number;
                Copy(tool, slot, "origin", "rotation", "holderClass", "toolType", "applications", "xAxis", "yAxis", "zAxis", "spindleAxis");
            }
        }

        var generated = JsonSerializer.SerializeToElement(result);
        _ = KinematicTree.ForPreview(generated);
        token.ThrowIfCancellationRequested();
        if (generateBodies && bodies.Count > 0) generated = PublishBodies(result, bodies, token);
        return new
        {
            schema = "mm.multi-head/1", definition = generated, mount = mountId, branchRoot = id, added,
            recipe = new { definition, head },
            cellConnectors = KinematicCell.GeneratorInlet(tree, parent, mountId, "head")
        };

        JsonObject Add(string nodeId, string kind, string parentId)
        {
            KinematicTree.CheckId(nodeId, nodeId);
            var node = new JsonObject { ["id"] = nodeId, ["kind"] = kind, ["parent"] = parentId };
            nodes.Add(node);
            added.Add(nodeId);
            return node;
        }
    }

    private static JsonElement.ArrayEnumerator Items(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 512)
            throw Error(path, "expected an array with 1–512 entries");
        return value.EnumerateArray();
    }

    private static bool Present(JsonElement value) => value.ValueKind != JsonValueKind.Undefined;

    private static int ReadInt(JsonElement value, string path, int minimum, int? fallback = null)
    {
        if (!Present(value) && fallback.HasValue) return fallback.Value;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number) || number < minimum)
            throw Error(path, $"expected an integer at least {minimum}");
        return number;
    }

    private static void Copy(JsonObject output, Dictionary<string, JsonElement> input, params string[] keys)
    {
        foreach (string key in keys)
            if (Present(input[key])) output[key] = JsonNode.Parse(input[key].GetRawText());
    }

    private static McpException Error(string path, string message) => new($"MULTI_HEAD_INPUT: {path}: {message}");
}
