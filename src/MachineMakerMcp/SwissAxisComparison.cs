using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed class SwissAxisComparison
{
    private sealed record Row(string Role, string ParentRole, string Axis, string Connection,
        double[] DirectionInBaseAtHome, string Units, double Min, double Max, bool LimitsEnabled, string Control,
        double? Home = null, double? Design = null, double? Scale = null, bool? Inverted = null);

    private sealed record Difference(string Role, string Field, object Expected, object? Actual);

    private readonly Dictionary<string, Row> rows = new(StringComparer.Ordinal);

    private SwissAxisComparison() { }

    internal bool IncludesY2 => rows.ContainsKey("Y2");

    internal static SwissAxisComparison Parse(JsonElement input)
    {
        const string error = "SWISS_EXPECTED_AXES_INVALID";
        static bool Invalid(string value) => string.IsNullOrWhiteSpace(value) || value.Length > 128 ||
            value.Any(char.IsControl) || value != value.Trim();
        static bool Finite(double? value) => value is null || double.IsFinite(value.Value);

        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() is < 1 or > 256)
            throw new McpException(error);
        var spec = new SwissAxisComparison();
        try
        {
            foreach (var item in input.EnumerateArray())
            {
                var row = item.Deserialize<Row>(SwissTools.Input) ?? throw new JsonException();
                // Only omission skips a check. Explicit null must not silently disable it.
                if (item.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.Null) ||
                    !Finite(row.Home) || !Finite(row.Design) || !Finite(row.Scale) ||
                    Invalid(row.Role) || Invalid(row.ParentRole) || Invalid(row.Axis) || Invalid(row.Connection) ||
                    Invalid(row.Units) || Invalid(row.Control) || !double.IsFinite(row.Min) ||
                    !double.IsFinite(row.Max) || row.Min > row.Max || row.DirectionInBaseAtHome.Length != 3 ||
                    !(Math.Abs(row.DirectionInBaseAtHome.Sum(v => v * v) - 1) <= 1e-8) ||
                    !spec.rows.TryAdd(row.Role, row))
                    throw new McpException(error);
            }
        }
        catch (JsonException) { throw new McpException(error); }
        return spec;
    }

    internal object Compare(SwissChains chains)
    {
        var actual = new Dictionary<string, (SwissChainNode Node, string Parent)>(StringComparer.Ordinal);
        // Y2 is a separate branch on Type A, outside the four holder and spindle paths.
        var paths = new List<SwissChainNode[]> { chains.Lathe7, chains.Axial11, chains.MainSpindle, chains.SubSpindle };
        if (IncludesY2 && chains.Y2 is { } y2) paths.Add(y2);
        foreach (var path in paths)
        for (int i = 0; i < path.Length; i++)
        {
            var node = path[i];
            if (node.Joint == null) continue;
            if (i == 0) throw new McpException("SWISS_AXIS_READBACK_FAILED");
            var parent = path[i - 1].Role;
            // X1 and Y1 are shared by both tool paths. A different joint with the same role is ambiguous.
            if (actual.TryGetValue(node.Role, out var seen) &&
                (seen.Node.Guid != node.Guid || seen.Parent != parent))
                throw new McpException("SWISS_AXIS_READBACK_FAILED");
            actual[node.Role] = (node, parent);
        }

        var missingFromSpec = actual.Keys.Except(rows.Keys).Order(StringComparer.Ordinal).ToArray();
        var missingFromSkeleton = rows.Keys.Except(actual.Keys).Order(StringComparer.Ordinal).ToArray();
        var differences = new List<Difference>();
        foreach (var (role, (node, parent)) in actual)
        {
            if (!rows.TryGetValue(role, out var row)) continue;
            var joint = node.Joint!;
            void Check(string field, object expected, object? value)
            {
                if (!Equals(expected, value)) differences.Add(new(role, field, expected, value));
            }
            Check("parentRole", row.ParentRole, parent);
            Check("axis", row.Axis, node.Axis);
            Check("connection", row.Connection, node.Connection);
            Check("units", row.Units, joint.Units);
            Check("min", row.Min, joint.Min);
            Check("max", row.Max, joint.Max);
            Check("limitsEnabled", row.LimitsEnabled, joint.LimitsEnabled);
            Check("control", row.Control, joint.Control);
            if (row.Home is double home) Check("home", home, joint.Home);
            if (row.Design is double design) Check("design", design, joint.Design);
            if (row.Scale is double scale) Check("scale", scale, joint.Scale);
            if (row.Inverted is bool inverted) Check("inverted", inverted, joint.Inverted);
            var direction = joint.DirectionInBaseAtHome;
            if (direction.Length != 3 || !direction.Zip(row.DirectionInBaseAtHome).All(
                    pair => Math.Abs(pair.First - pair.Second) <= 1e-8))
                differences.Add(new(role, "directionInBaseAtHome", row.DirectionInBaseAtHome, direction));
        }
        return new
        {
            matches = differences.Count == 0 && missingFromSpec.Length == 0 && missingFromSkeleton.Length == 0,
            actualCount = actual.Count, expectedCount = rows.Count, missingFromSpec, missingFromSkeleton, differences
        };
    }
}
