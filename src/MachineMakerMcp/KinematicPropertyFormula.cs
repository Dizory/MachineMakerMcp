using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed class KinematicPropertyFormula
{
    private const int MaxFormulaLength = 512;
    private static readonly Regex Reference = new(@"\[(?<updated>new:)?(?<path>[^\[\]]+)\]|(?<![A-Za-z0-9_])x(?![A-Za-z0-9_])");
    private readonly KinematicStandardProperties.Property _property;
    private readonly string _formula;
    private readonly string _context;

    private KinematicPropertyFormula(KinematicStandardProperties.Property property, string formula)
    {
        _property = property;
        _formula = formula;
        _context = Context(property);
        if (property.Kind is not ("integer" or "number"))
            throw Error("formulas require a numeric destination");
        if (formula.Length > MaxFormulaLength)
            throw Error($"formula exceeds {MaxFormulaLength} characters");
    }

    internal static KinematicPropertyFormula Parse(KinematicStandardProperties.Property property, JsonElement value)
    {
        string context = Context(property);
        var fields = KinematicTree.Fields(value, context, "formula");
        string formula = KinematicTree.ReadText(fields["formula"], context + ".formula");
        return new KinematicPropertyFormula(property, formula);
    }

    internal IEnumerable<string> UpdatedReferences => Reference.Matches(_formula)
        .Where(match => match.Groups["updated"].Success)
        .Select(match => match.Groups["path"].Value);

    internal string Format(Func<string, bool, double?> resolve)
    {
        // [new:Path] can read a prepared edit. [Path] and x read the original values.
        // Only invariant numeric literals enter the arithmetic parser.
        string expanded = Reference.Replace(_formula, match =>
        {
            string path = match.Groups["path"].Success ? match.Groups["path"].Value : _property.Path;
            bool updated = match.Groups["updated"].Success;
            if (resolve(path, updated) is not { } number)
                throw Error($"'{path}' has no readable numeric value");
            return "(" + number.ToString("R", CultureInfo.InvariantCulture) + ")";
        });

        double result;
        try
        {
            result = new KinematicExpression(expanded, _context).Evaluate(0);
        }
        catch (McpException ex)
        {
            string prefix = $"KINEMATIC_DRIVE: {_context}: ";
            string message = ex.Message.StartsWith(prefix, StringComparison.Ordinal) ? ex.Message[prefix.Length..] : ex.Message;
            throw Error(message + " (after resolving references)");
        }

        if (!KinematicStandardProperties.IsValidNumber(_property, result))
            throw Error("formula result is outside the allowed numeric range");
        if (_property.Kind == "integer")
        {
            if (result != Math.Truncate(result) || result is < int.MinValue or > int.MaxValue)
                throw Error("formula result must be an Int32 integer");
            return ((int)result).ToString(CultureInfo.InvariantCulture);
        }
        return result.ToString("R", CultureInfo.InvariantCulture);
    }

    private McpException Error(string message) => new($"KINEMATIC_STANDARD_PROPERTIES: {_context}: {message}");

    private static string Context(KinematicStandardProperties.Property property) => $"properties.{property.Path}.value";
}
