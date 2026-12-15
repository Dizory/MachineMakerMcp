using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicSettings
{
    internal static XElement Point(string name, JsonElement input, string prefix = "")
    {
        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() != 3)
            throw new McpException("KINEMATIC_POINT: " + name);
        return new XElement(name, "XYZ".Select((c, i) => Value(prefix + c, Number(input[i], name))));
    }

    internal static XElement Value(string key, object value) => new(key, new XAttribute("DefaultValue", value));

    internal static double Number(JsonElement input, string path) =>
        input.ValueKind == JsonValueKind.Number && input.TryGetDouble(out var value) && float.IsFinite((float)value)
            ? value : throw new McpException("KINEMATIC_NUMBER: " + path);

    internal static void ToolChange(XElement machine, JsonElement input, KinematicTree? tree = null)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return;
        var fields = KinematicTree.Fields(input, "toolChange", "positions", "mode", "outputMode");
        var state = machine.Element("MachineStateParameters")!;
        var axes = state.Elements().ToLookup(axis => (string?)axis.Element("Address")?.Attribute("DefaultValue"));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var values = new List<string>();
        if (fields["positions"].ValueKind != JsonValueKind.Object)
            throw new McpException("KINEMATIC_TOOL_CHANGE_POSITIONS");
        foreach (var item in fields["positions"].EnumerateObject())
        {
            var key = item.Name;
            if (!seen.Add(key) || !Regex.IsMatch(key, @"\A[A-Za-z][A-Za-z0-9_]*\z") ||
                axes[key].ToArray() is not [var axis] || axis.Elements("Address").Count() != 1)
                throw new McpException("KINEMATIC_TOOL_CHANGE_AXIS: " + key);
            var node = tree?.Nodes.Single(n => n.Address == key);
            if (node != null && tree!.Equipment.IsInactive(node.Id))
                throw new McpException("KINEMATIC_TOOL_CHANGE_INACTIVE: " + key);
            var number = Number(item.Value, key);
            if (!item.Value.TryGetDecimal(out var position) ||
                !JsonElement.DeepEquals(item.Value, JsonSerializer.SerializeToElement(position)) ||
                node?.Stations != null && !double.IsInteger(number) ||
                position < Limit("Min", -1000000000m) || position > Limit("Max", 1000000000m))
                throw new McpException("KINEMATIC_TOOL_CHANGE_RANGE: " + key);
            values.Add(FormattableString.Invariant($"{key}({position:0.############################})"));

            decimal Limit(string name, decimal fallback)
            {
                if (axis.Element(name) == null) return fallback;
                if (axis.Elements(name).ToArray() is not [var field] ||
                    !decimal.TryParse((string?)field.Attribute("DefaultValue"), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var bound))
                    throw new McpException("KINEMATIC_TOOL_CHANGE_LIMIT: " + key);
                return bound;
            }
        }
        if (values.Count == 0) throw new McpException("KINEMATIC_TOOL_CHANGE_POSITIONS");
        Set(machine, "ToolChangeMachineState", string.Join(" ", values));
        if (fields["mode"].ValueKind == JsonValueKind.Undefined &&
            fields["outputMode"].ValueKind == JsonValueKind.Undefined) return;
        var config = Child(machine, "ToolChange");
        Option("mode", "Using", "Auto", "Anyway", "DoNotUse");
        Option("outputMode", "OutputMode", "Tooltip", "RefPoint", "Machine");

        void Option(string key, string property, params string[] choices)
        {
            if (fields[key].ValueKind == JsonValueKind.Undefined) return;
            var text = KinematicTree.ReadText(fields[key], "toolChange." + key);
            if (!choices.Contains(text)) throw new McpException("KINEMATIC_TOOL_CHANGE_MODE: " + key);
            Set(config, property, text);
        }
        static XElement Child(XElement parent, string key)
        {
            var children = parent.Elements().Where(e => KinematicCollisions.Id(e) == key).ToArray();
            if (children.Length == 0)
            {
                var added = new XElement(key);
                parent.Add(added);
                return added;
            }
            if (children.Length != 1 || children[0].Name != key)
                throw new McpException("KINEMATIC_TOOL_CHANGE_LAYOUT: " + key);
            return children[0];
        }
        static void Set(XElement parent, string key, string value)
        {
            var child = Child(parent, key);
            if (child.HasElements || !string.IsNullOrWhiteSpace(child.Value) || child.Attribute("DefaultValueExpression") != null)
                throw new McpException("KINEMATIC_TOOL_CHANGE_LAYOUT: " + key);
            child.SetAttributeValue("DefaultValue", value);
        }
    }
}
