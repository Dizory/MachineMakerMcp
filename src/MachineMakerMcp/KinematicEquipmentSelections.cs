using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicEquipmentSelections
{
    internal sealed record Descriptor(string Id, string Connector, string ActiveNode, string[] Branches);

    internal static void Apply(XElement schema, JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return;
        if (input.ValueKind != JsonValueKind.Array)
            throw Error("equipmentSelections", "expected an array");

        var nodes = SchemaNodes(schema);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changes = new List<(XAttribute Field, string ActiveNode)>();
        foreach (var item in input.EnumerateArray())
        {
            string path = $"equipmentSelections[{changes.Count}]";
            var fields = KinematicTree.Fields(item, path, "id", "activeNode");
            string id = KinematicTree.ReadText(fields["id"], path + ".id");
            string activeNode = KinematicTree.ReadText(fields["activeNode"], path + ".activeNode");
            if (!seen.Add(id) || nodes[id].Take(2).ToArray() is not [var selector] ||
                KinematicCollisions.Id(selector) != id || !IsEquipmentSelector(schema, selector) ||
                ActiveField(selector) is not { } field)
                throw Error(path + ".id", "expected a unique equipment selector with a literal ActiveNode");
            if (!Branches(selector).Contains(activeNode, StringComparer.Ordinal))
                throw Error(path + ".activeNode", "expected an unambiguous direct branch ID");
            changes.Add((field, activeNode));
        }

        foreach (var (field, activeNode) in changes)
            field.Value = activeNode;
    }

    internal static Descriptor[] Describe(XElement schema) =>
        SchemaNodes(schema).Where(g => g.Take(2).Count() == 1)
            .Select(g => g.First()).Where(e => IsEquipmentSelector(schema, e) && ActiveField(e) != null)
            .Select(e => new Descriptor(KinematicCollisions.Id(e), KinematicCollisions.Id(e.Parent!),
                ActiveField(e)!.Value, Branches(e))).ToArray();

    private static ILookup<string, XElement> SchemaNodes(XElement schema) =>
        schema.Descendants().Where(OsdTools.IsBranchElement)
            .ToLookup(KinematicCollisions.Id, StringComparer.OrdinalIgnoreCase);

    private static bool IsEquipmentSelector(XElement schema, XElement element) =>
        element.Name == "SCType" && element.Attribute("ID") is { Value.Length: > 0 } &&
        (string?)element.Attribute("Type") == "TCaseNode" && element.Parent is { } connector &&
        (connector == schema || OsdTools.IsBranchElement(connector)) &&
        bool.TryParse((string?)connector.Attribute("IsMechanismSelectorConnector"), out bool enabled) && enabled &&
        element.Ancestors().TakeWhile(e => e != schema).All(OsdTools.IsBranchElement);

    private static XAttribute? ActiveField(XElement selector) =>
        selector.Elements().Where(e => KinematicCollisions.Id(e) == "ActiveNode" || e.Name == "ActiveNode")
            .Take(2).ToArray() is [var field] &&
        field.Name == "ActiveNode" && field.Attribute("ID") == null &&
        field.Attribute("DefaultValueExpression") == null && !field.HasElements &&
        string.IsNullOrWhiteSpace(field.Value) ? field.Attribute("DefaultValue") : null;

    private static string[] Branches(XElement selector) =>
        selector.Elements().GroupBy(KinematicCollisions.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Take(2).ToArray() is [var branch] && branch.Name == "SCType" &&
                branch.Attribute("ID") is { Value.Length: > 0 } && OsdTools.IsBranchElement(branch))
            .Select(g => g.Key).ToArray();

    private static McpException Error(string path, string message) =>
        new($"KINEMATIC_TEMPLATE_EQUIPMENT_SELECTION: {path}: {message}");
}
