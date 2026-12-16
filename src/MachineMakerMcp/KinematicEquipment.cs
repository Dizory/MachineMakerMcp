using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed class KinematicEquipment
{
    private sealed record Selector(string Connector, string Id, string ActiveNode,
        string EmptyNode, KinematicNode[] Branches, string Mechanism);

    private readonly List<Selector> selectors = [];
    private readonly HashSet<string> inactive = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> positionerTables = new(StringComparer.Ordinal);

    internal bool IsInactive(string nodeId) => inactive.Contains(nodeId);
    internal string? PositionerTable(string workpieceId) => positionerTables.GetValueOrDefault(workpieceId);
    internal static string? NativeFamily(string? mechanism) => mechanism switch
    {
        "MultiToolHead" => "MachineEquipment",
        "FixedTable" or "FixedObject" => "StaticObject",
        "RotaryTable1Axis" or "RotaryTable2Axes" => "RotaryPositioner",
        _ => null
    };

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
            var fields = KinematicTree.Fields(entry, path, "connector", "selector", "activeNode", "emptyNode", "branches", "mechanism");
            string mechanism = KinematicTree.ReadText(fields["mechanism"], path + ".mechanism", "MachineEquipment");
            if (mechanism != "MachineEquipment" && NativeFamily(mechanism) == null)
                throw Error(path + ".mechanism", "unknown equipment mechanism");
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
                if (mechanism == "MultiToolHead" &&
                    tree.Nodes.Count(child => child.Parent == id && child.MultiToolBlock) != 1)
                    throw Error(branchPath, "MultiToolHead requires one direct multiToolBlock child");
                if (mechanism is "FixedTable" or "FixedObject")
                {
                    var children = tree.Nodes.Where(child => child.Parent == id).ToArray();
                    if (mechanism == "FixedObject" && children.Length != 0)
                        throw Error(branchPath, "FixedObject requires a single stationary body");
                    if (mechanism == "FixedTable")
                    {
                        var holders = tree.Nodes.Where(holder => holder.Kind == "workpiece" && holder.Parent is { } frame &&
                            nodes[frame].Kind == "fixed" && nodes[frame].Parent == id &&
                            holder.OriginExpressions == null && nodes[frame].OriginExpressions == null).ToArray();
                        if (holders is not [var workpiece] || !usedIds.Add("ConnectorBlock" + workpiece.Id))
                            throw Error(branchPath, "FixedTable requires one workpiece connector on a fixed surface");
                        if (children.Any(child => child.Kind != "fixed") ||
                            tree.Nodes.Any(child => child.IsMotion && BelowBranch(child)))
                            throw Error(branchPath, "FixedTable cannot contain moving axes");
                        result.positionerTables.Add(workpiece.Id, id);
                    }

                    bool BelowBranch(KinematicNode child)
                    {
                        for (var ancestor = child.Parent; ancestor != null; ancestor = nodes[ancestor].Parent)
                            if (ancestor == id) return true;
                        return false;
                    }
                }
                if (mechanism is "RotaryTable1Axis" or "RotaryTable2Axes")
                {
                    var table = RotaryChild(id);
                    if (mechanism == "RotaryTable2Axes") table = RotaryChild(table.Id);
                    var holders = tree.Nodes.Where(holder => holder.Kind == "workpiece" && holder.Parent is { } frame &&
                        nodes[frame].Kind == "fixed" && nodes[frame].Parent == table.Id &&
                        holder.OriginExpressions == null && nodes[frame].OriginExpressions == null).ToArray();
                    if (holders is not [var workpiece] || !usedIds.Add("ConnectorBlock" + workpiece.Id))
                        throw Error(branchPath, "positioner requires an unambiguous workpiece connector on the final axis");
                    result.positionerTables.Add(workpiece.Id, table.Id);

                    KinematicNode RotaryChild(string parent) => tree.Nodes.Where(child => child.Parent == parent &&
                        child.Kind is "fixed" or "linear" or "rotary").ToArray() is [var child] &&
                        child is { Kind: "rotary", Drive: null } ? child : throw Error(branchPath, "expected a single independent rotary child");
                }
                branches.Add(node);
            }
            if (active != empty && branches.All(branch => branch.Id != active))
                throw Error(path + ".activeNode", "expected the empty node or a declared branch");
            result.selectors.Add(new(connector, selector, active, empty, branches.ToArray(), mechanism));
        }

        // The nodes are parent-first, so an inactive outer branch masks every
        // descendant, including the selected branches of nested connectors.
        foreach (var node in tree.Nodes)
        {
            if (branchStates.GetValueOrDefault(node.Id) || node.Parent != null && result.IsInactive(node.Parent))
                result.inactive.Add(node.Id);
        }
        return result;
    }

    internal void Apply(IReadOnlyDictionary<string, XElement> elements, Guid machineGuid)
    {
        // A connector may also be a branch root. Apply the connector type first
        // so the equipment mount type takes precedence regardless of entry order.
        foreach (var entry in selectors)
        {
            var connector = elements[entry.Connector];
            connector.SetAttributeValue("Type", "TMachineNode");
            connector.SetAttributeValue("IsMechanismSelectorConnector", "True");
        }
        foreach (var entry in selectors)
        {
            var connector = elements[entry.Connector];
            var selector = Item(entry.Id, "TCaseNode", Value("ActiveNode", entry.ActiveNode),
                Item(entry.EmptyNode, "TMachineNode"));
            if (NativeFamily(entry.Mechanism) != null)
                selector.SetAttributeValue("SelectorMehansismBaseIDs", string.Join(",", entry.Branches.Select(branch => branch.Id)));
            foreach (var branch in entry.Branches)
            {
                var mount = elements[branch.Id];
                mount.Remove();
                mount.SetAttributeValue("Type", entry.Mechanism is "FixedTable" or "FixedObject"
                    ? "TMachineNode" : "TMachineEquipmentBaseNode");
                mount.Element("Matrix")?.Remove();
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{machineGuid:D}/{branch.Id}"));
                var guid = new Guid(hash.AsSpan(0, 16));
                var p = branch.Origin;
                var r = branch.Rotation;
                // Both representations describe the same pose. MachineCore chooses one based
                // on the kind of equipment connector used to load the mechanism.
                mount.AddFirst(
                    Item("MechanismType", "String", new XAttribute("DefaultValue", entry.Mechanism)),
                    Item("MechanismGuid", "String", new XAttribute("DefaultValue", guid.ToString("D"))),
                    new XElement("TransformData", Value("X", p[0]), Value("Y", p[1]), Value("Z", p[2]),
                        Value("Rx", r[0]), Value("Ry", r[1]), Value("Rz", r[2])),
                    new XElement("Matrix", Item("EquipmentPose", "TComplexTransformation3d",
                        new XElement("Translation", Value("X", p[0]), Value("Y", p[1]), Value("Z", p[2])),
                        new XElement("Rotation", Value("Convention", "EulerXYZ"),
                            Value("R1", r[0]), Value("R2", r[1]), Value("R3", r[2])))));
                if (NativeFamily(entry.Mechanism) is { } family)
                {
                    mount.SetAttributeValue("Caption", branch.Id);
                    mount.AddFirst(Item("MechanismFamily", "String", new XAttribute("DefaultValue", family)),
                        Item("MechanismBrand", "String", new XAttribute("DefaultValue", "")));
                }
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
