using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed class KinematicEquipment
{
    private sealed record Selector(string Connector, string Id, string ActiveNode,
        string EmptyNode, KinematicNode[] Branches);

    private readonly List<Selector> selectors = [];
    private readonly HashSet<string> inactive = new(StringComparer.Ordinal);

    internal bool IsInactive(string nodeId) => inactive.Contains(nodeId);

    internal static KinematicEquipment Parse(KinematicTree tree, JsonElement definition)
    {
        var result = new KinematicEquipment();
        if (!definition.TryGetProperty("equipment", out var entries)) return result;
        if (entries.ValueKind != JsonValueKind.Array)
            throw Error("equipment", "expected an array");

        var nodes = tree.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var usedIds = tree.Nodes.Select(node => node.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var node in tree.Nodes.Where(node => node.Kind == "workpiece"))
            usedIds.Add(node.Id + "WorkpieceWrapper");
        foreach (var node in tree.Nodes.Where(node => node.OriginExpressions != null))
            usedIds.Add(node.Id + "OriginFrame");
        var occupiedConnectors = new HashSet<string>(StringComparer.Ordinal);
        var branchStates = new Dictionary<string, bool>(StringComparer.Ordinal);
        int index = 0;
        foreach (var entry in entries.EnumerateArray())
        {
            string path = $"equipment[{index++}]";
            var fields = KinematicTree.Fields(entry, path, "connector", "selector", "activeNode", "emptyNode", "branches");
            string Read(string property) => KinematicTree.ReadText(fields[property], path + "." + property);
            string NewId(string property)
            {
                string value = Read(property);
                KinematicTree.CheckId(value, path + "." + property);
                if (!usedIds.Add(value))
                    throw Error(path + "." + property, $"duplicate ID '{value}'");
                return value;
            }

            string connector = Read("connector");
            if (!nodes.TryGetValue(connector, out var owner) || owner.Kind != "fixed")
                throw Error(path + ".connector", "expected a fixed node ID");
            if (!occupiedConnectors.Add(connector))
                throw Error(path + ".connector", "only one selector per connector");
            string selector = NewId("selector");
            string empty = NewId("emptyNode");
            string active = Read("activeNode");
            if (fields["branches"].ValueKind != JsonValueKind.Array || fields["branches"].GetArrayLength() == 0)
                throw Error(path + ".branches", "expected a nonempty array of node IDs");
            var branches = new List<KinematicNode>();
            foreach (var item in fields["branches"].EnumerateArray())
            {
                string branchPath = $"{path}.branches[{branches.Count}]";
                string id = KinematicTree.ReadText(item, branchPath);
                if (!nodes.TryGetValue(id, out var node) || node.Parent != connector || node.Kind != "fixed")
                    throw Error(branchPath, "expected a direct fixed child of the connector");
                if (node.OriginExpressions != null)
                    throw Error(branchPath, "equipment mounting coordinates must be explicit numbers");
                if (!branchStates.TryAdd(id, id != active))
                    throw Error(branchPath, $"duplicate branch '{id}'");
                branches.Add(node);
            }
            if (active != empty && branches.All(branch => branch.Id != active))
                throw Error(path + ".activeNode", "expected the empty node or a declared branch");
            result.selectors.Add(new(connector, selector, active, empty, branches.ToArray()));
        }

        var branchMembers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in tree.Nodes)
        {
            bool belowBranch = node.Parent != null && branchMembers.Contains(node.Parent);
            if (occupiedConnectors.Contains(node.Id) && (belowBranch || branchStates.ContainsKey(node.Id)))
                throw Error("equipment", $"nested equipment connector '{node.Id}'");
            if (branchStates.ContainsKey(node.Id) || belowBranch)
                branchMembers.Add(node.Id);
            if (branchStates.GetValueOrDefault(node.Id) || node.Parent != null && result.IsInactive(node.Parent))
                result.inactive.Add(node.Id);
        }
        return result;
    }

    internal void Apply(IReadOnlyDictionary<string, XElement> elements, Guid machineGuid)
    {
        foreach (var entry in selectors)
        {
            var connector = elements[entry.Connector];
            connector.SetAttributeValue("Type", "TMachineNode");
            connector.SetAttributeValue("IsMechanismSelectorConnector", "True");
            var selector = Item(entry.Id, "TCaseNode", Value("ActiveNode", entry.ActiveNode),
                Item(entry.EmptyNode, "TMachineNode"));
            foreach (var branch in entry.Branches)
            {
                var mount = elements[branch.Id];
                mount.Remove();
                mount.SetAttributeValue("Type", "TMachineEquipmentBaseNode");
                mount.Element("Matrix")?.Remove();
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{machineGuid:D}/{branch.Id}"));
                var guid = new Guid(hash.AsSpan(0, 16));
                var p = branch.Origin;
                var r = branch.Rotation;
                // Both representations describe the same pose. MachineCore chooses one based
                // on the kind of equipment connector used to load the mechanism.
                mount.AddFirst(
                    Item("MechanismType", "String", new XAttribute("DefaultValue", "MachineEquipment")),
                    Item("MechanismGuid", "String", new XAttribute("DefaultValue", guid.ToString("D"))),
                    new XElement("TransformData", Value("X", p[0]), Value("Y", p[1]), Value("Z", p[2]),
                        Value("Rx", r[0]), Value("Ry", r[1]), Value("Rz", r[2])),
                    new XElement("Matrix", Item("EquipmentPose", "TComplexTransformation3d",
                        new XElement("Translation", Value("X", p[0]), Value("Y", p[1]), Value("Z", p[2])),
                        new XElement("Rotation", Value("Convention", "EulerXYZ"),
                            Value("R1", r[0]), Value("R2", r[1]), Value("R3", r[2])))));
                selector.Add(mount);
            }
            connector.Add(selector);
        }
    }

    private static XElement Item(string id, string type, params object[] content) =>
        new("SCType", new XAttribute("ID", id), new XAttribute("Type", type), content);

    private static XElement Value(string name, object value) => new(name, new XAttribute("DefaultValue", value));

    private static McpException Error(string path, string message) => new($"KINEMATIC_EQUIPMENT: {path}: {message}");
}
