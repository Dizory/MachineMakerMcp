using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicFloor
{
    private const string Error = "KINEMATIC_FLOOR_CS";
    private const string FloorNode = "FloorNode";
    private const string FloorCS = "FloorCS";
    private const string Activation = "FloorCSToolActivated";
    private static readonly string[] Coordinates = ["X", "Y", "Z"];
    private static readonly string[] Angles = ["R1", "R2", "R3"];

    private sealed record Settings(float[] Origin, float[] Rotation, bool ToolActivated);

    internal static void Apply(XElement machine, JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return;
        var fields = KinematicTree.Fields(input, "floorCS", "origin", "rotation", "toolActivated");
        if (fields.Values.All(value => value.ValueKind == JsonValueKind.Undefined)) throw new McpException(Error);
        var schema = Schema(machine);
        var previous = Find(schema);
        var current = previous == null ? new Settings([0, 0, 0], [0, 0, 0], false) : Read(previous);
        var origin = Vector("origin", current.Origin);
        var rotation = Vector("rotation", current.Rotation);
        bool activated = fields["toolActivated"].ValueKind switch
        {
            JsonValueKind.Undefined => current.ToolActivated,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new McpException(Error + ": toolActivated")
        };

        var pose = Item(FloorCS, "TComplexTransformation3d", FloorCS);
        var translation = new XElement("Translation");
        var orientation = new XElement("Rotation", KinematicSettings.Value("Convention", "FixedXYZ"));
        for (int i = 0; i < 3; i++)
        {
            translation.Add(KinematicSettings.Value(Coordinates[i], origin[i].ToString("R", CultureInfo.InvariantCulture)));
            orientation.Add(KinematicSettings.Value(Angles[i], rotation[i].ToString("R", CultureInfo.InvariantCulture)));
        }
        pose.Add(translation, orientation);
        // MM19 loads the activation flag by presence, including on an attribute with value False.
        if (activated) pose.SetAttributeValue(Activation, "True");
        var floor = Item(FloorNode, "TMachineNode", "Floor");
        floor.SetAttributeValue("IsFloor", "True");
        floor.Add(pose);
        if (previous == null) schema.Add(floor);
        else previous.ReplaceWith(floor);

        float[] Vector(string name, float[] fallback)
        {
            var value = fields[name];
            if (value.ValueKind == JsonValueKind.Undefined) return fallback;
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
                throw new McpException(Error + ": " + name);
            return value.EnumerateArray().Select(v =>
            {
                double number = KinematicSettings.Number(v, "floorCS." + name);
                float rounded = (float)number;
                return number != 0 && rounded == 0 ? throw new McpException(Error + ": " + name) : rounded;
            }).ToArray();
        }
    }

    internal static object? Describe(XElement machine)
    {
        var floor = Find(Schema(machine));
        if (floor == null) return null;
        var settings = Read(floor);
        return new { origin = settings.Origin, rotation = settings.Rotation, toolActivated = settings.ToolActivated };
    }

    internal static bool IsActivation(XElement element, XAttribute attribute) =>
        attribute.Name == Activation && attribute.Value == "True" &&
        IsItem(element, FloorCS, "TComplexTransformation3d") && element.Parent is { } floor &&
        IsItem(floor, FloorNode, "TMachineNode") && (string?)floor.Attribute("IsFloor") == "True" &&
        floor.Parent?.Name == "Schema";

    private static XElement Schema(XElement machine) => machine.Elements("Schema").ToArray() is [var schema]
        ? schema : throw new McpException(Error + ": Schema");

    private static XElement? Find(XElement schema)
    {
        var candidates = schema.Descendants().Where(e =>
            KinematicCollisions.Id(e).Equals(FloorNode, StringComparison.OrdinalIgnoreCase) ||
            e.Attributes().Any(a => a.Name.LocalName.Equals("IsFloor", StringComparison.OrdinalIgnoreCase))).ToArray();
        if (candidates.Length == 0) return null;
        if (candidates is not [var floor] || floor.Parent != schema || !IsItem(floor, FloorNode, "TMachineNode") ||
            !bool.TryParse((string?)floor.Attribute("IsFloor"), out bool flagged) || !flagged)
            throw new McpException(Error + ": FloorNode");
        return floor;
    }

    private static Settings Read(XElement floor)
    {
        if (floor.Elements().ToArray() is not [var pose] || !IsItem(pose, FloorCS, "TComplexTransformation3d") ||
            pose.Elements().Count() != 2 || floor.Attributes().Any(a => a.Name.Namespace != XNamespace.None ||
                a.Name.LocalName is not ("ID" or "Type" or "type" or "Caption" or "IsFloor")) ||
            pose.Attributes().Any(a => a.Name.Namespace != XNamespace.None ||
                a.Name.LocalName is not ("ID" or "Type" or "type" or "Caption" or Activation)))
            throw new McpException(Error + ": FloorCS");
        var translation = Child(pose, "Translation");
        var orientation = Child(pose, "Rotation");
        if (translation.HasAttributes || translation.Elements().Count() != 3 || orientation.HasAttributes ||
            orientation.Elements().Count() != 4 || Literal(orientation, "Convention") != "FixedXYZ")
            throw new McpException(Error + ": FloorCS");
        return new Settings(Coordinates.Select(key => Coordinate(translation, key)).ToArray(),
            Angles.Select(key => Coordinate(orientation, key)).ToArray(), pose.Attribute(Activation) != null);
    }

    private static XElement Child(XElement parent, string key) => parent.Elements().Where(e =>
        KinematicCollisions.Id(e).Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray() is [var node] &&
        node.Name == key ? node : throw new McpException(Error + ": " + key);

    private static string Literal(XElement parent, string key)
    {
        var child = Child(parent, key);
        if (child.HasElements || !string.IsNullOrWhiteSpace(child.Value) ||
            child.Attributes().ToArray() is not [var value] || value.Name != "DefaultValue")
            throw new McpException(Error + ": " + key);
        return value.Value;
    }

    private static float Coordinate(XElement parent, string key) =>
        float.TryParse(Literal(parent, key), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) && float.IsFinite(value)
        ? value : throw new McpException(Error + ": " + key);

    private static bool IsItem(XElement element, string id, string type) => element.Name == "SCType" &&
        (string?)element.Attribute("ID") == id &&
        element.Attributes().Where(a => a.Name == "Type" || a.Name == "type").ToArray() is [var declared] &&
        declared.Value == type;

    private static XElement Item(string id, string type, string caption) => new("SCType", new XAttribute("ID", id),
        new XAttribute("Type", type), new XAttribute("Caption", caption));
}
