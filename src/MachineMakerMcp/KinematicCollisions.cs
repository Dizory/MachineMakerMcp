using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

// CDIgnoreList is an exclusion list. Never infer additional exclusions from geometry.
internal static class KinematicCollisions
{
    internal static string Id(XElement e) => (string?)e.Attribute("ID") ?? e.Name.LocalName;

    private static ILookup<string, XElement> Targets(XElement machine)
    {
        var schema = machine.Element("Schema")!;
        return schema.DescendantsAndSelf().Where(e => e == schema ||
            e.Name == "SCType" && ((string?)e.Attribute("Type") is "TMachineAxis" or "TMachineNode" or "TMachineEquipmentBaseNode" or "TToolAxisX" or "TToolAxisY" or "TToolAxisZ" ||
                e.Element("ImageFile") != null) ||
            e.Name != "SCType" && (e.Element("ImageFile") != null ||
                (string?)machine.Attribute("Type") == "SwissLathe2ChannelTemplate" &&
                (e.Name.LocalName.StartsWith("Axis", StringComparison.Ordinal) ||
                 e.Name.LocalName.EndsWith("Spindle", StringComparison.Ordinal))))
            .ToLookup(Id, StringComparer.Ordinal);
    }

    internal static void Apply(XElement machine, JsonElement definition, KinematicTree? tree = null)
    {
        if (!definition.TryGetProperty("collisionPairs", out var pairs)) return;
        if (pairs.ValueKind != JsonValueKind.Array || pairs.GetArrayLength() > 512)
            throw new McpException("COLLISION_PAIRS_FORMAT");
        var targets = Targets(machine);
        var seen = new HashSet<(string, string)>();
        var array = new XElement("SCArray");
        foreach (var item in pairs.EnumerateArray())
        {
            var fields = KinematicTree.Fields(item, "collisionPairs", "node1", "node2",
                "withChildren1", "withChildren2");
            string Node(string key)
            {
                var id = KinematicTree.ReadText(fields[key], "collisionPairs." + key);
                return tree != null && id == "Base" ? "Schema" : id;
            }
            string a = Node("node1"), b = Node("node2");
            if (a == b) throw new McpException("COLLISION_PAIR_SAME_NODE");
            if (!seen.Add(string.CompareOrdinal(a,b) < 0 ? (a,b) : (b,a)))
                throw new McpException("COLLISION_PAIR_DUPLICATE");
            XElement Side(int n, string id)
            {
                bool children = fields["withChildren" + n].ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False or JsonValueKind.Undefined => false,
                    _ => throw new McpException("COLLISION_PAIRS_FORMAT")
                };
                var nodes = targets[id].ToArray();
                if (nodes.Length == 0) throw new McpException("COLLISION_NODE_UNKNOWN: " + id);
                if (nodes.Length != 1) throw new McpException("COLLISION_NODE_AMBIGUOUS: " + id);
                var models = children ? nodes[0].DescendantsAndSelf() : [nodes[0]];
                if (!models.Any(e => !string.IsNullOrWhiteSpace((string?)e.Element("ImageFile")?.Attribute("DefaultValue"))))
                    throw new McpException("COLLISION_NODE_NO_MODEL: " + id);
                return new XElement("Node" + n, new XElement("NodeID", id),
                    new XElement("WithChildren", children.ToString()));
            }
            array.Add(new XElement("CollisionPair", Side(1,a), Side(2,b)));
        }
        var simulation = machine.Element("Simulation");
        if (simulation == null) machine.Add(simulation = new XElement("Simulation"));
        if (machine.Elements("Simulation").Count() != 1 || simulation.Elements("CDIgnoreList").Count() > 1)
            throw new McpException("COLLISION_PAIRS_FORMAT");
        simulation.SetElementValue("CDIgnoreList", "");
        simulation.Element("CDIgnoreList")!.Add(array);
    }

    internal static object[] Inspect(XDocument doc)
    {
        var result = new List<object>();
        foreach (var machine in doc.Descendants("SCType").Where(m => m.Element("Schema") != null))
        {
            var targets = Targets(machine);
            foreach (var row in machine.Elements("Simulation").Elements("CDIgnoreList").Elements("SCArray").Elements("CollisionPair"))
            {
                if (result.Count >= 512) throw new McpException("COLLISION_PAIRS_LIMIT");
                (string? id, bool? children, string status) Side(string name)
                {
                    var side = row.Element(name);
                    var id = (string?)side?.Element("NodeID");
                    if (string.IsNullOrWhiteSpace(id) ||
                        !bool.TryParse((string?)side?.Element("WithChildren"), out var children))
                        return (id, null, "invalid");
                    var nodes = targets[id].ToArray();
                    if (nodes.Length != 1) return (id, children, nodes.Length == 0 ? "unresolved" : "ambiguous");
                    var models = children ? nodes[0].DescendantsAndSelf() : [nodes[0]];
                    return (id, children, models.Any(e => !string.IsNullOrWhiteSpace(
                        (string?)e.Element("ImageFile")?.Attribute("DefaultValue"))) ? "explicit_image" : "no_explicit_image");
                }
                var a = Side("Node1");
                var b = Side("Node2");
                result.Add(new { node1 = a.id, node2 = b.id, withChildren1 = a.children,
                    withChildren2 = b.children, status1 = a.status, status2 = b.status });
            }
        }
        return result.ToArray();
    }
}
