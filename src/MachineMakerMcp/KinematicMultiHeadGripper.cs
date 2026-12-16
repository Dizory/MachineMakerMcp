using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_parallel_gripper", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Собрать захват с двумя синхронными губками и TCP приложения Gripper. Возвращает definition и рецепт повторной сборки.")]
    public static Task<string> GenerateParallelGripper(
        [Description("{id,parent?,origin?,rotation?,channel?,body?,image?,address,travel,closedGap,jawSize,tcp:{number,origin?,rotation?},clampId?}. " +
            "travel — ход одной губки, closedGap — зазор при нулевом ходе. Губки движутся по ±X в системе захвата. " +
            "jawSize — размеры XYZ в мм, нижний торец на Z=0 в системе захвата. clampId по умолчанию 0. " +
            "body={size,center?,color?} либо image={path,sha256} для корпуса. Для редактирования измените рецепт и передайте его снова.")]
        JsonElement gripper,
        [Description("Исходное definition.nodes до добавления захвата. Без него создаётся самостоятельное дерево.")]
        JsonElement? definition = null, CancellationToken cancellationToken = default) =>
        Run(cancellationToken, () => Task.FromResult(KinematicMultiHead.GenerateGripper(definition, gripper, cancellationToken)));
}

internal static partial class KinematicMultiHead
{
    internal static object GenerateGripper(JsonElement? definition, JsonElement gripper, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var fields = KinematicTree.Fields(gripper, "gripper", "id", "parent", "origin", "rotation", "channel",
            "body", "image", "address", "travel", "closedGap", "jawSize", "tcp", "clampId");
        string id = KinematicTree.ReadText(fields["id"], "gripper.id");
        string parent = KinematicTree.ReadText(fields["parent"], "gripper.parent", "Base");
        KinematicTree.CheckId(id, "gripper.id");
        var source = definition ?? JsonSerializer.SerializeToElement(new
        {
            name = id, group = "Milling", nodes = new[] { new { id = "Base", kind = "base" } }
        });
        var tree = KinematicTree.Parse(source);
        var byId = tree.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        if (!byId.TryGetValue(parent, out var owner) || owner.Kind is "tool" or "workpiece" || tree.Equipment.IsInactive(parent))
            throw Error("gripper.parent", "expected an active mount node");
        while (!owner.IsMotion && owner.Parent is { } ancestor) owner = byId[ancestor];
        int channel = ReadInt(fields["channel"], "gripper.channel", 0, owner.IsMotion ? owner.Channel : 1);
        int clampId = ReadInt(fields["clampId"], "gripper.clampId", 0, 0);
        double travel = Length("travel", 0.001);
        double closedGap = Length("closedGap", 0);
        var size = ReadVector(fields["jawSize"], "gripper.jawSize");
        if (size.Any(value => value is < 0.001 or > 10000))
            throw Error("gripper.jawSize", "expected dimensions from 0.001 to 10000 mm");
        string address = KinematicTree.ReadText(fields["address"], "gripper.address");
        var tcpFields = KinematicTree.Fields(fields["tcp"], "gripper.tcp", "number", "origin", "rotation");
        int number = ReadInt(tcpFields["number"], "gripper.tcp.number", 1);
        if (tree.Nodes.Any(node => node.Kind == "tool" && node.Channel == channel && node.Number == number))
            throw Error("gripper.tcp.number", "expected an unused tool number in this channel");

        var output = JsonNode.Parse(source.GetRawText())!.AsObject();
        var nodes = output["nodes"]!.AsArray();
        var bodies = new List<Body>();
        var mount = Add(id, "fixed", parent);
        ApplyFrame(mount, fields, "gripper", bodies);
        string primary = id + "Jaw1", secondary = id + "Jaw2", tcpId = id + "Tcp";
        var firstJaw = AddJaw(primary, 1);
        firstJaw["address"] = address;
        firstJaw["control"] = "Manual";
        firstJaw["channel"] = channel;
        firstJaw["clampId"] = clampId;
        var secondJaw = AddJaw(secondary, -1);
        secondJaw["drive"] = JsonSerializer.SerializeToNode(new { source = primary, ratio = 1 });
        var tcp = Add(tcpId, "tool", id);
        tcp["number"] = number;
        tcp["channel"] = channel;
        tcp["applications"] = new JsonArray("Gripper");
        Copy(tcp, tcpFields, "origin", "rotation");

        _ = KinematicTree.ForPreview(JsonSerializer.SerializeToElement(output));
        var result = PublishBodies(output, bodies, token);
        return new
        {
            schema = "mm.parallel-gripper/1", definition = result, draftArguments = new { definition = result },
            recipe = new { definition = source, gripper }, mount = id, tcp = tcpId,
            command = new { address, channel, clampId, source = primary, min = 0, max = travel },
            cellConnectors = KinematicCell.GeneratorInlet(tree, parent, id, "gripper")
        };

        double Length(string key, double min)
        {
            double value = KinematicSettings.Number(fields[key], "gripper." + key);
            return value >= min && value <= 10000 ? value : throw Error("gripper." + key, "invalid length in mm");
        }

        JsonObject Add(string nodeId, string kind, string parentId)
        {
            var node = new JsonObject { ["id"] = nodeId, ["kind"] = kind, ["parent"] = parentId };
            nodes.Add(node);
            return node;
        }

        JsonObject AddJaw(string nodeId, double sign)
        {
            var jaw = Add(nodeId, "linear", id);
            jaw["origin"] = JsonSerializer.SerializeToNode(new[] { sign * (closedGap + size[0]) / 2, 0, size[2] / 2 });
            jaw["direction"] = JsonSerializer.SerializeToNode(new[] { sign, 0d, 0d });
            jaw["min"] = 0;
            jaw["max"] = travel;
            var mesh = new KinematicSolidMesh();
            mesh.Box([0, 0, 0], size);
            bodies.Add(new Body(jaw, mesh, [0.76, 0.79, 0.82]));
            return jaw;
        }
    }
}
