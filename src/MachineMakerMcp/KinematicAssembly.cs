using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicAssembly
{
    private const string Error = "KINEMATIC_ROBOT_ASSEMBLY";
    private const string Joint34 = "IsConnected34Joints";
    private static readonly (string Key, string Element)[] Couplings =
    [
        ("parallelJoints23", "IsParallelJoints23"),
        ("connectedJoints34", Joint34),
        ("connectedJoints46", "IsConnected46Joints"),
        ("connectedJoints56", "IsConnected56Joints")
    ];

    internal static void Apply(XElement machine, JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return;
        if (!IsRobot(machine)) throw new McpException(Error + ": a robot template or group Robot is required");
        var fields = KinematicTree.Fields(input, "assembly", Couplings.Select(pair => pair.Key).ToArray());
        var control = ControlData(machine);
        var changes = new List<(string Element, string Value, XElement? Current)>();
        foreach (var (key, element) in Couplings)
        {
            var value = fields[key];
            if (value.ValueKind == JsonValueKind.Undefined) continue;
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new McpException(Error + ": " + key);
            var current = control == null ? null : Child(control, element);
            if (current != null) Read(current, element);
            changes.Add((element, value.GetBoolean() ? "True" : "False", current));
        }
        if (changes.Count == 0) throw new McpException(Error);

        if (control == null)
        {
            control = new XElement("ControlData");
            machine.Add(control);
        }
        foreach (var (element, value, current) in changes)
        {
            if (current != null)
                current.SetAttributeValue("DefaultValue", value);
            else if (element == Joint34)
                control.Add(new XElement("SCType", new XAttribute("ID", element), new XAttribute("Type", "String"),
                    new XAttribute("Caption", element), new XAttribute("Enabled", "False"), new XAttribute("DefaultValue", value)));
            else control.Add(KinematicSettings.Value(element, value));
        }
    }

    internal static object? Describe(XElement machine)
    {
        if (!IsRobot(machine) || ControlData(machine) is not { } control) return null;
        var values = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (key, element) in Couplings)
            if (Child(control, element) is { } field && Read(field, element) is { } value)
                values.Add(key, value);
        return values.Count == 0 ? null : values;
    }

    internal static bool IsRobot(XElement machine)
    {
        if (Child(machine, "Group") is { } group)
            return (string?)group.Attribute("DefaultValue") == "Robot";
        return KinematicTemplateEditor.Type(machine) is { } type &&
            (type == "AbstractArticulatedRobot" || KinematicStandard.IsRobotLayout(type));
    }

    private static XElement? ControlData(XElement machine)
    {
        var control = Child(machine, "ControlData");
        if (control != null && (!string.IsNullOrWhiteSpace(control.Value) ||
            control.Attribute("DefaultValue") != null ||
            !CompatibleType(control, "ComplexType"))) throw new McpException(Error + ": ControlData");
        return control;
    }

    private static XElement? Child(XElement parent, string name)
    {
        var matches = parent.Elements().Where(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            KinematicCollisions.Id(e).Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) return null;
        if (matches is not [var field] || KinematicCollisions.Id(field) != name ||
            (field.Name != name && field.Name != "SCType")) throw new McpException(Error + ": " + name);
        return field;
    }

    private static bool? Read(XElement field, string name)
    {
        if (field.HasElements || !string.IsNullOrWhiteSpace(field.Value) ||
            !CompatibleType(field, name == Joint34 ? "String" : "Boolean") || field.Attributes().Any(a =>
                a.Name.LocalName.Equals("DefaultValueExpression", StringComparison.OrdinalIgnoreCase) ||
                a.Name != "DefaultValue" && a.Name.LocalName.Equals("DefaultValue", StringComparison.OrdinalIgnoreCase)))
            throw new McpException(Error + ": " + name);
        if (field.Attribute("DefaultValue") is not { } raw) return null;
        return bool.TryParse(raw.Value, out bool value) ? value : throw new McpException(Error + ": " + name);
    }

    private static bool CompatibleType(XElement field, string type) =>
        field.Attributes().Where(a => a.Name.LocalName.Equals("Type", StringComparison.OrdinalIgnoreCase)).ToArray() switch
        {
            [] => field.Name != "SCType",
            [var declared] => (declared.Name == "Type" || declared.Name == "type") &&
                declared.Value.Equals(type, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
}
