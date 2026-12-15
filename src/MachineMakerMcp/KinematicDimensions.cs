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

    private static double ParseNumber(string text)
    {
        if (!double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            throw new McpException("KINEMATIC_DIMENSION_EXPRESSION");

        return value;
    }
}
