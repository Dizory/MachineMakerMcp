using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicPropertyFormula
{
    private const int MaxFormulaLength = 512;
    private static readonly Regex Reference = new(@"\[(?<path>[^\[\]]+)\]|(?<![A-Za-z0-9_])x(?![A-Za-z0-9_])");

    internal static string Format(KinematicStandardProperties.Property property, JsonElement value,
        Func<string, double?> resolve)
    {
        string context = $"properties.{property.Path}.value";
        var fields = KinematicTree.Fields(value, context, "formula");
        string formula = KinematicTree.ReadText(fields["formula"], context + ".formula");
        if (property.Kind is not ("integer" or "number"))
            throw Error("formulas require a numeric destination");
        if (formula.Length > MaxFormulaLength)
            throw Error($"formula exceeds {MaxFormulaLength} characters");

        // The resolver reads the original XML and catalog before any updates are applied.
        // Only invariant numeric literals enter the arithmetic parser.
        string expanded = Reference.Replace(formula, match =>
        {
            string path = match.Groups["path"].Success ? match.Groups["path"].Value : property.Path;
            if (resolve(path) is not { } number)
                throw Error($"'{path}' has no readable numeric value");
            return "(" + number.ToString("R", CultureInfo.InvariantCulture) + ")";
        });

        double result;
        try
        {
            result = new KinematicExpression(expanded, context).Evaluate(0);
        }
        catch (McpException ex)
        {
            string prefix = $"KINEMATIC_DRIVE: {context}: ";
            string message = ex.Message.StartsWith(prefix, StringComparison.Ordinal) ? ex.Message[prefix.Length..] : ex.Message;
            throw Error(message + " (after resolving references)");
        }

        if (!KinematicStandardProperties.IsValidNumber(property, result))
            throw Error("formula result is outside the allowed numeric range");
        if (property.Kind == "integer")
        {
            if (result != Math.Truncate(result) || result is < int.MinValue or > int.MaxValue)
                throw Error("formula result must be an Int32 integer");
            return ((int)result).ToString(CultureInfo.InvariantCulture);
        }
        return result.ToString("R", CultureInfo.InvariantCulture);

        McpException Error(string message) => new($"KINEMATIC_STANDARD_PROPERTIES: {context}: {message}");
    }
}
