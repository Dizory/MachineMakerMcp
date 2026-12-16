using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicDimensions
{
    private const string Identifier = "[A-Za-z_][A-Za-z0-9_]*";
    private const string Magnitude = "[0-9]+(?:\\.[0-9]+)?";
    private const string Reference = @"\[MachineDimensions\.(?<name>" + Identifier + @")\]";

    private static readonly Regex NamePattern = new(@"\A" + Identifier + @"\z");
    private static readonly Regex MatrixDimensionPath = new(@"\A" + Identifier + @"\." + Identifier + @"\z");
    private const string MatrixDimensionPrefix = "[MachineDimensions.";
    private static readonly Regex ExpressionPattern = new(@"\A(?:(?<number>-?" + Magnitude
        + @")|(?<negative>-)" + Reference + "|" + Reference + @"(?:\+(?<offset>" + Magnitude + @"))?)\z");

    internal static Dictionary<string, double> Parse(JsonElement definition)
    {
        var dimensions = new Dictionary<string, double>(StringComparer.Ordinal);
        var found = false;
        foreach (var section in definition.EnumerateObject())
        {
            if (!section.NameEquals("machineDimensions"))
                continue;
            if (found || section.Value.ValueKind != JsonValueKind.Object)
                throw new McpException("KINEMATIC_DIMENSIONS_FORMAT");

            found = true;
            foreach (var property in section.Value.EnumerateObject())
            {
                if (!NamePattern.IsMatch(property.Name)
                    || property.Value.ValueKind != JsonValueKind.Number
                    || !property.Value.TryGetDouble(out var value)
                    || !double.IsFinite(value)
                    || !dimensions.TryAdd(property.Name, value))
                    throw new McpException($"KINEMATIC_DIMENSION_INVALID: {property.Name}");
            }
        }

        return dimensions;
    }

    internal static double Evaluate(string expression, IReadOnlyDictionary<string, double> dimensions)
    {
        var match = ExpressionPattern.Match(expression);
        if (!match.Success)
            throw new McpException("KINEMATIC_DIMENSION_EXPRESSION");

        var number = match.Groups["number"];
        if (number.Success)
            return ParseNumber(number.Value);

        var name = match.Groups["name"].Value;
        if (!dimensions.TryGetValue(name, out var value))
            throw new McpException($"KINEMATIC_DIMENSION_UNKNOWN: {name}");

        var offset = match.Groups["offset"];
        if (offset.Success)
            value += ParseNumber(offset.Value);
        if (match.Groups["negative"].Success)
            value = -value;
        if (!double.IsFinite(value))
            throw new McpException($"KINEMATIC_DIMENSION_NONFINITE: {name}");

        return value;
    }

    internal static void Append(XElement machine, IReadOnlyDictionary<string, double> dimensions)
    {
        if (dimensions.Count == 0)
            return;

        machine.Add(new XElement("SCType",
            new XAttribute("ID", "MachineDimensions"),
            new XAttribute("Caption", "Machine dimensions"),
            new XAttribute("Type", "ComplexType"),
            dimensions.Select(dimension => new XElement("SCType",
                new XAttribute("ID", dimension.Key),
                new XAttribute("Caption", dimension.Key),
                new XAttribute("Type", "Double"),
                new XAttribute("DefaultValue", dimension.Value.ToString("R", CultureInfo.InvariantCulture))))));
    }

    // MM19's Matrix reader uses the first two IDs below MachineDimensions.
    // Require a direct, unambiguous group and leaf to avoid first-match lookup.
    internal static string MatrixLink(XElement machine, string path)
    {
        ReadMatrixDimension(machine, path);
        return MatrixDimensionPrefix + path + "]";
    }

    internal static bool TryReadMatrixLink(XElement machine, string value, out double result)
    {
        result = 0;
        if (!value.StartsWith(MatrixDimensionPrefix, StringComparison.Ordinal) || !value.EndsWith(']'))
            return false;
        string path = value[MatrixDimensionPrefix.Length..^1];
        if (!MatrixDimensionPath.IsMatch(path))
            return false;
        result = ReadMatrixDimension(machine, path);
        return true;
    }

    private static double ReadMatrixDimension(XElement machine, string path)
    {
        if (!MatrixDimensionPath.IsMatch(path) || path.Contains("ToolLength", StringComparison.Ordinal))
            throw new McpException("KINEMATIC_DIMENSION_LINK_PATH");

        string[] ids = path.Split('.');
        bool HasId(XElement element, string id) =>
            KinematicCollisions.Id(element).Equals(id, StringComparison.OrdinalIgnoreCase);
        if (ids[0].Equals("MachineDimensions", StringComparison.OrdinalIgnoreCase) ||
            ids[0].Equals(ids[1], StringComparison.OrdinalIgnoreCase) ||
            machine.Elements().Where(e => HasId(e, "MachineDimensions") ||
                (string?)e.Attribute("Type") == "MachineDimensions" ||
                (string?)e.Attribute("type") == "MachineDimensions").Take(2).ToArray() is not [var sizes] ||
            KinematicCollisions.Id(sizes) != "MachineDimensions" ||
            sizes.Descendants().Where(e => HasId(e, ids[0])).Take(2).ToArray() is not [var group] ||
            group.Parent != sizes || KinematicCollisions.Id(group) != ids[0] ||
            group.Descendants().Where(e => HasId(e, ids[1])).Take(2).ToArray() is not [var field] ||
            field.Parent != group || KinematicCollisions.Id(field) != ids[1] ||
            field.HasElements || !string.IsNullOrWhiteSpace(field.Value) ||
            field.Attribute("DefaultValueExpression") != null ||
            !double.TryParse((string?)field.Attribute("DefaultValue"), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            throw new McpException("KINEMATIC_DIMENSION_LINK_TARGET: " + path);
        return value;
    }

    private static double ParseNumber(string text)
    {
        if (!double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            throw new McpException("KINEMATIC_DIMENSION_EXPRESSION");

        return value;
    }
}
