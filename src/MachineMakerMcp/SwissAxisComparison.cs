using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed class SwissAxisComparison
{
    private sealed record Row(string Role, string ParentRole, string Axis, string Connection,
        double[] DirectionInBaseAtHome, string Units, double Min, double Max, bool LimitsEnabled, string Control,
        double? Home = null, double? Design = null, double? Scale = null, bool? Inverted = null)
    {
        internal (string Suffix, double Bound)? LimitViolation(double value)
        {
            if (!LimitsEnabled) return null;
            if (value < Min) return ("BelowMin", Min);
            if (value > Max) return ("AboveMax", Max);
            return null;
        }
    }

    private sealed record Difference(string Role, string Field, object Expected, object? Actual);
    private sealed record XmlDifference(string Axis, string Field, double Expected, double Actual);
    private sealed record UnresolvedAxis(string Axis, string Status);

    private readonly Dictionary<string, Row> rows = new(StringComparer.Ordinal);

    private SwissAxisComparison() { }

    internal bool IncludesY2 => rows.ContainsKey("Y2");

    // The skeleton is keyed by role. Explicit XML state parameters are keyed by axis instead.
    internal bool HasUniqueAxisNames =>
        rows.Values.Select(r => r.Axis).Distinct(StringComparer.Ordinal).Count() == rows.Count;

    // Keep the original JSON value for checks at axis limits. Directions use a geometric tolerance.
    internal static bool ExactScalar(JsonElement item, string field, double? value) =>
        value is null || ExactScalar(item.GetProperty(field), value.Value);

    internal static bool ExactScalar(JsonElement number, double value) =>
        double.IsFinite(value) && JsonElement.DeepEquals(number, JsonSerializer.SerializeToElement(value));

    internal static SwissAxisComparison Parse(JsonElement input)
    {
        const string error = "SWISS_EXPECTED_AXES_INVALID";
        static bool Invalid(string value) => string.IsNullOrWhiteSpace(value) || value.Length > 128 ||
            value.Any(char.IsControl) || value != value.Trim();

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
                    !ExactScalar(item, "min", row.Min) || !ExactScalar(item, "max", row.Max) ||
                    !ExactScalar(item, "home", row.Home) || !ExactScalar(item, "design", row.Design) ||
                    !ExactScalar(item, "scale", row.Scale) ||
                    Invalid(row.Role) || Invalid(row.ParentRole) || Invalid(row.Axis) || Invalid(row.Connection) ||
                    Invalid(row.Units) || Invalid(row.Control) || row.Min > row.Max ||
                    row.DirectionInBaseAtHome.Length != 3 ||
                    !(Math.Abs(row.DirectionInBaseAtHome.Sum(v => v * v) - 1) <= 1e-8) ||
                    !spec.rows.TryAdd(row.Role, row))
                    throw new McpException(error);
            }
        }
        catch (JsonException) { throw new McpException(error); }
        return spec;
    }

    internal static SwissAxisComparison ParseXmlExpectations(JsonElement input)
    {
        var spec = Parse(input);
        if (!spec.HasUniqueAxisNames)
            throw new McpException("SWISS_EXPECTED_AXES_INVALID");
        return spec;
    }

    internal double[] HeadOffsetInBase(double x1Mm, double y1Mm)
    {
        double[] offset = [0, 0, 0];
        AddTravel("Y1", "Base", y1Mm);
        AddTravel("X1", "Y1", x1Mm);
        return offset;

        void AddTravel(string role, string parent, double position)
        {
            if (!rows.TryGetValue(role, out var row) || row.Axis != role || row.ParentRole != parent ||
                row.Connection != "Linear" || row.Control != "Continues" || row.Units != "mm" ||
                !row.LimitsEnabled || row.Scale != 1 || row.Inverted != false || row.Design is null ||
                row.Home is not double home)
                throw new McpException("SWISS_BASE_AXES");
            if (!double.IsFinite(position) || row.LimitViolation(position) != null || row.LimitViolation(home) != null)
                throw new McpException("SWISS_BASE_RANGE");

            // Both directions are already in Base, even when X1 has a rotated local frame.
            for (int i = 0; i < 3; i++)
                offset[i] += row.DirectionInBaseAtHome[i] * (position - home);
            if (!offset.All(double.IsFinite)) throw new McpException("SWISS_BASE_RANGE");
        }
    }

    internal object CompareXmlParameters(OsdTools.XmlAxisParameter[] parameters)
    {
        var actual = parameters.ToDictionary(p => p.Axis, StringComparer.Ordinal);
        var differences = new List<XmlDifference>();
        var unresolved = new List<UnresolvedAxis>();
        int comparedFields = 0;
        foreach (var row in rows.Values)
        {
            if (!actual.TryGetValue(row.Axis, out var item) || item.Status is not ("ok" or "limits_only"))
            {
                unresolved.Add(new(row.Axis, item?.Status ?? "unsupported"));
                continue;
            }

            void Check(string field, double expected, double value)
            {
                comparedFields++;
                if (expected != value) differences.Add(new(row.Axis, field, expected, value));
            }
            Check("min", row.Min, item.Min!.Value);
            Check("max", row.Max, item.Max!.Value);
            if (item.InitialValue is not double initial)
            {
                if (row.Home != null || row.LimitsEnabled)
                    unresolved.Add(new(row.Axis, item.Status));
                continue;
            }
            if (row.Home is double home) Check("home", home, initial);

            // Apply the caller's limits separately to keep comparedFields counting field equalities.
            if (row.LimitViolation(initial) is { } violation)
                differences.Add(new(row.Axis, "initial" + violation.Suffix, violation.Bound, initial));
        }
        return new
        {
            matches = differences.Count == 0 && unresolved.Count == 0,
            expectedCount = rows.Count, comparedCount = rows.Count - unresolved.Count, comparedFields,
            kinematicsChecked = false, unitsChecked = false, differences, unresolved
        };
    }

    // The preview depends only on the shared linear branch. Other axes retain
    // their own differences and missing rows in the full assembly comparison.
    internal JsonObject? PreviewBasePose(SwissNative.ReadBack data)
    {
        if (!SwissHomeFrame.Confirmed(data) || !AssemblyTools.IsRigid(data.X1ToBaseAtReadback!) ||
            !rows.TryGetValue("Y1", out var y) || y.Home is not double y1Mm ||
            !rows.TryGetValue("X1", out var x) || x.Home is not double x1Mm ||
            rows.Values.Count(r => r.Axis is "X1" or "Y1") != 2) return null;

        try { HeadOffsetInBase(x1Mm, y1Mm); }
        catch (McpException ex) when (ex.Message is "SWISS_BASE_AXES" or "SWISS_BASE_RANGE") { return null; }

        var chains = data.KinematicChains!;
        var differences = new List<Difference>();
        foreach (var path in new[] { chains.Lathe7, chains.Axial11 })
        {
            CompareRow(y, path[1], path[0].Role, differences);
            CompareRow(x, path[2], path[1].Role, differences);
        }
        if (differences.Count != 0) return null;
        return JsonSerializer.SerializeToNode(new
        {
            frame = "Base", units = "mm", x1ToBaseAtHome = data.X1ToBaseAtReadback,
            x1Mm, y1Mm, expectedAxes = new[] { y, x }
        }, JsonSerializerOptions.Web)!.AsObject();
    }

    private static void CompareRow(Row row, SwissChainNode node, string parent, List<Difference> differences)
    {
        string role = row.Role;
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
        if (row.LimitViolation(joint.Home) is { } violation)
            differences.Add(new(role, "home" + violation.Suffix, violation.Bound, joint.Home));
        if (row.Design is double design) Check("design", design, joint.Design);
        if (row.Scale is double scale) Check("scale", scale, joint.Scale);
        if (row.Inverted is bool inverted) Check("inverted", inverted, joint.Inverted);
        var direction = joint.DirectionInBaseAtHome;
        if (direction.Length != 3 || !direction.Zip(row.DirectionInBaseAtHome).All(
                pair => Math.Abs(pair.First - pair.Second) <= 1e-8))
            differences.Add(new(role, "directionInBaseAtHome", row.DirectionInBaseAtHome, direction));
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
            CompareRow(row, node, parent, differences);
        }
        return new
        {
            matches = differences.Count == 0 && missingFromSpec.Length == 0 && missingFromSkeleton.Length == 0,
            actualCount = actual.Count, expectedCount = rows.Count, missingFromSpec, missingFromSkeleton, differences
        };
    }
}
