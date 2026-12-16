using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "assemble_kinematic_cell", ReadOnly = true, Idempotent = true),
     Description("Собирает явные кинематические деревья в ячейку. Совмещает неподвижную монтажную точку модуля с узлом уже собранного дерева. Возвращает draftArguments для create_kinematic_draft.")]
    public static string AssembleKinematicCell(
        [Description("Название ячейки.")] string name,
        [Description("Группа ячейки. Группа каждого модуля должна совпадать.")] string group,
        [Description(KinematicCell.ModuleContract)] JsonElement modules,
        [Description(KinematicCell.LinkContract)] JsonElement? links = null) =>
        JsonSerializer.Serialize(KinematicCell.Assemble(name, group, modules, links).Response, JsonSerializerOptions.Web);
}

internal static partial class KinematicCell
{
    internal sealed record Result(JsonElement Definition, IReadOnlyList<object> Modules)
    {
        internal object Response => new
        {
            schema = "mm.kinematic-cell/1", modules = Modules, draftArguments = new { definition = Definition }
        };
    }

    internal static Result Assemble(string name, string group, JsonElement modules, JsonElement? links = null)
    {
        var nodes = new JsonArray(new JsonObject { ["id"] = "Base", ["kind"] = "base" });
        var equipment = new JsonArray();
        var collisions = new JsonArray();
        var submachines = new JsonArray();
        var latheConnectors = new JsonArray();
        var dimensions = new JsonObject();
        var available = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Base"] = null };
        var collisionSubtrees = new HashSet<string>(StringComparer.Ordinal);
        var parameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var holders = new HashSet<(string Kind, int Channel, int Number)>();
        var report = new List<object>();

        var records = ReadModules(modules, group);
        var connectors = IndexConnectors(records);
        foreach (var module in OrderModules(records, connectors, available))
        {
            var fields = module.Fields;
            string prefix = module.Namespace;
            string Id(string key) => prefix + "_" + key;
            string parent = module.Connection == null ? module.Parent : connectors[module.Connection.Host].CellNode;
            string mount = module.Connection == null ? module.Mount : module.Connectors[module.Connection.Mount].Node;
            for (string? ancestor = parent; ancestor != null; ancestor = available[ancestor])
                if (collisionSubtrees.Contains(ancestor))
                    throw Error(prefix + ": mounting here would extend a collision exclusion from " + ancestor);
            var parts = module.Parts;
            var tree = module.Tree;
            var byId = tree.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
            if (!byId.ContainsKey(mount)) throw Error(prefix + ": unknown mounting point " + mount);
            if (!IsFixedMount(mount, byId))
                throw Error(prefix + ": mounting point must have a fixed chain with numeric offsets");

            var addresses = tree.Nodes.Select(node => node.Address ?? node.Drive?.OutputAddress).OfType<string>().ToArray();
            var map = KinematicTree.Fields(fields["addresses"], prefix + ".addresses", addresses)
                .ToDictionary(field => field.Key,
                    field => KinematicTree.ReadText(field.Value, prefix + ".addresses." + field.Key), StringComparer.Ordinal);
            foreach (var (key, value) in tree.Dimensions)
            {
                string id = Id(key);
                if (dimensions.ContainsKey(id)) throw Error("duplicate dimension " + id);
                dimensions.Add(id, value);
            }

            double[] frame = KinematicPoses.Solve(tree, null).Single(pose => pose.Node.Id == mount).World;
            var (offset, rotation) = InversePose(frame);
            string attachmentId = Id("MountFrame");
            var attachment = new JsonObject { ["id"] = attachmentId, ["parent"] = parent, ["kind"] = "fixed" };
            foreach (string key in new[] { "origin", "rotation" })
                if (fields[key].ValueKind != JsonValueKind.Undefined) attachment[key] = Copy(fields[key]);
            nodes.Add(attachment);
            if (!available.TryAdd(attachmentId, parent)) throw Error("duplicate cell node " + attachmentId);

            var moduleHolders = new HashSet<(string Kind, int Channel, int Number)>();
            foreach (var authored in parts["nodes"].EnumerateArray())
            {
                var node = Copy(authored).AsObject();
                string localId = node["id"]!.GetValue<string>();
                var source = byId[localId];
                string id = Id(localId);
                string cellParent = localId == "Base" ? attachmentId : Id(source.Parent!);
                if (!available.TryAdd(id, cellParent)) throw Error("duplicate cell node " + id);
                if (source.Image is { Frame: not "local" })
                    throw Error(id + ": use an OSD in local coordinates");
                if (source.Kind is "tool" or "workpiece" && source.Number > 0)
                {
                    var socket = (source.Kind, source.Channel, source.Number);
                    if (holders.Contains(socket)) throw Error(id + ": holder number already used on this channel");
                    moduleHolders.Add(socket);
                }

                node["id"] = id;
                node["parent"] = cellParent;
                if (localId == "Base")
                {
                    node["parent"] = attachmentId;
                    node["kind"] = "fixed";
                    node["origin"] = JsonSerializer.SerializeToNode(offset);
                    node["rotation"] = JsonSerializer.SerializeToNode(rotation);
                }
                Rewrite(node, Id, "spindleAxis", "toolAxis", "visibleWithTool", "xAxis", "yAxis", "zAxis");
                if (source.Address is { } address)
                {
                    string parameterId = Id(source.ParameterId!);
                    if (!parameters.Add(parameterId)) throw Error("duplicate parameter " + parameterId);
                    node["parameterId"] = parameterId;
                    node["address"] = map[address];
                }
                if (node["drive"] is JsonObject drive)
                {
                    Rewrite(drive, Id, "source");
                    Rewrite(drive, address => map[address], "outputAddress");
                }
                if (source.OriginExpressions is { } expressions)
                {
                    var origin = node["origin"]!.AsArray();
                    for (int i = 0; i < expressions.Length; i++)
                        if (expressions[i] is { } expression)
                            origin[i] = expression.Replace("[MachineDimensions.", "[MachineDimensions." + prefix + "_",
                                StringComparison.Ordinal);
                }
                nodes.Add(node);
            }
            holders.UnionWith(moduleHolders);

            Append("equipment", equipment, entry =>
            {
                Rewrite(entry, Id, "connector", "selector", "activeNode", "emptyNode");
                var branches = entry["branches"]!.AsArray();
                for (int i = 0; i < branches.Count; i++) branches[i] = Id(branches[i]!.GetValue<string>());
            });
            Append("latheConnectors", latheConnectors, entry =>
            {
                Rewrite(entry, Id, "id", "selector");
                Rewrite(entry, owner => owner switch
                {
                    "Base" or "Schema" => Id("Base"),
                    _ when owner.StartsWith("Schema/", StringComparison.Ordinal) =>
                        "Schema/" + attachmentId + "/" + Id("Base") + "/" +
                        string.Join('/', owner.Split('/').Skip(1).Select(Id)),
                    _ => Id(owner)
                }, "owner");
            });
            Append("collisionPairs", collisions, entry =>
            {
                Rewrite(entry, Id, "node1", "node2");
                foreach (int side in new[] { 1, 2 })
                    if (entry["withChildren" + side]?.GetValue<bool>() == true)
                        collisionSubtrees.Add(entry["node" + side]!.GetValue<string>());
            });
            Append("submachines", submachines, entry =>
            {
                Rewrite(entry, Id, "id", "toolNode", "workpieceNode", "xAxis", "yAxis", "zAxis", "uAxis",
                    "r1Axis", "r2Axis", "toolAxis", "originG54BaseNode");
                if (entry.ContainsKey("originG54") && entry["originG54BaseNode"]?.GetValue<string>() is not { Length: > 0 })
                    throw Error(prefix + ": submachine originG54 requires an explicit originG54BaseNode");
                foreach (string key in new[] { "approach", "retract" })
                    if (entry[key] is JsonArray rule)
                        for (int i = 0; i < rule.Count; i++)
                        {
                            string address = rule[i]!.GetValue<string>();
                            if (address == "XY")
                            {
                                if (map.GetValueOrDefault("X") != "X" || map.GetValueOrDefault("Y") != "Y")
                                    throw Error(prefix + ": cannot remap the combined XY motion rule");
                            }
                            else rule[i] = map[address];
                        }
            });
            report.Add(new
            {
                @namespace = prefix, parent, mount = Id(mount), root = Id("Base"), addresses = map,
                connection = module.Connection,
                connectors = module.Connectors.Values.Select(port => new
                {
                    id = port.Key, node = Id(port.Node), port.Kind, port.Role
                }).ToArray()
            });

            void Append(string key, JsonArray destination, Action<JsonObject> remap)
            {
                if (parts[key].ValueKind == JsonValueKind.Undefined) return;
                foreach (var value in parts[key].EnumerateArray())
                {
                    var entry = Copy(value).AsObject();
                    remap(entry);
                    destination.Add(entry);
                }
            }
        }

        ApplyLinks(links, records, nodes, submachines);
        var output = new JsonObject
        {
            ["name"] = name, ["group"] = group, ["nodes"] = nodes, ["equipment"] = equipment,
            ["collisionPairs"] = collisions, ["submachines"] = submachines, ["machineDimensions"] = dimensions
        };
        if (latheConnectors.Count > 0) output["latheConnectors"] = latheConnectors;
        var result = JsonSerializer.SerializeToElement(output);
        _ = KinematicTree.ForPreview(result);
        return new(result, report);
    }

    private static JsonNode Copy(JsonElement element) => JsonNode.Parse(element.GetRawText())!;

    private static void Rewrite(JsonObject json, Func<string, string> map, params string[] keys)
    {
        foreach (string key in keys)
            if (json[key]?.GetValue<string>() is { Length: > 0 } value) json[key] = map(value);
    }

    private static (double[] Origin, double[] Rotation) InversePose(double[] m)
    {
        double[] origin =
        [
            -(m[0] * m[3] + m[4] * m[7] + m[8] * m[11]),
            -(m[1] * m[3] + m[5] * m[7] + m[9] * m[11]),
            -(m[2] * m[3] + m[6] * m[7] + m[10] * m[11])
        ];
        double cosY = double.Hypot(m[0], m[1]), degrees = 180 / Math.PI;
        return (origin,
        [
            Math.Atan2(cosY > 1e-12 ? m[6] : -m[9], m[10]) * degrees,
            Math.Atan2(-m[2], cosY) * degrees,
            (cosY > 1e-12 ? Math.Atan2(m[1], m[0]) : 0) * degrees
        ]);
    }

    private static McpException Error(string message) => new("KINEMATIC_CELL: " + message);
}
