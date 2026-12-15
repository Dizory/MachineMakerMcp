using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Optional writes to a new Type A skeleton. Never derive them from expectedAxes.
internal sealed class SwissLinearLimits
{
    private sealed record Range(string Role, double Min, double Max);
    private readonly Range[] ranges;

    private SwissLinearLimits(Range[] ranges) => this.ranges = ranges;

    internal bool IncludesY2 => ranges.Any(row => row.Role == "Y2");

    internal static SwissLinearLimits Parse(JsonElement? input)
    {
        const string invalid = "SWISS_LINEAR_LIMITS_INVALID";
        if (input is null) return new([]);
        if (input.Value.ValueKind != JsonValueKind.Array || input.Value.GetArrayLength() is < 1 or > 6)
            throw new McpException(invalid);

        Range[] rows;
        try
        {
            rows = input.Value.Deserialize<Range[]>(SwissTools.Input) ?? throw new JsonException();
        }
        catch (JsonException) { throw new McpException(invalid); }

        var roles = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            // The skeleton keeps Home and Design at zero. MachineCore clips beyond +/- 1e9.
            if (row is null || row.Role is not ("X1" or "Y1" or "Z1" or "X2" or "Y2" or "Z2") ||
                !roles.Add(row.Role) || row.Min is not (>= -1e9 and <= 0) || row.Max is not (>= 0 and <= 1e9))
                throw new McpException(invalid);
            if (!Exact(row.Min, input.Value[i], "min") || !Exact(row.Max, input.Value[i], "max"))
                throw new McpException("SWISS_LINEAR_LIMITS_PRECISION");
        }
        return new(rows);

        static bool Exact(double value, JsonElement row, string field)
        {
            if (value != 0) return SwissWorker.ExactJointValue(value);
            // A nonzero JSON number can underflow to zero before the Single check.
            var text = row.GetProperty(field).GetRawText().AsSpan();
            int exponent = text.IndexOfAny('e', 'E');
            var mantissa = exponent < 0 ? text : text[..exponent];
            return !mantissa.ContainsAnyInRange('1', '9');
        }
    }

    internal void Apply(Func<string, object?> resolveNode)
    {
        // Resolve every requested connection before changing any joint, including optional Y2.
        var targets = Resolve(resolveNode);
        foreach (var (range, joint) in targets)
        {
            joint.Min = (float)range.Min;
            joint.Max = (float)range.Max;
        }
        CheckValues(targets);
    }

    // Resolve again on the separately reloaded skeleton. Never retain original node references.
    internal void Verify(Func<string, object?> resolveNode) => CheckValues(Resolve(resolveNode));

    private (Range Range, dynamic Joint)[] Resolve(Func<string, object?> resolveNode)
    {
        const string error = "SWISS_LINEAR_LIMITS_CONNECTION";
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var targets = new (Range, dynamic)[ranges.Length];
        for (int i = 0; i < ranges.Length; i++)
        {
            var range = ranges[i];
            dynamic node = resolveNode(range.Role) ?? throw new InvalidDataException(error);
            if (node.GetIncomingConnectionType().ToString() != "Linear" ||
                (string?)node.AxisParameters?.Address != range.Role)
                throw new InvalidDataException(error);
            dynamic joint = node.GetIncomingMovableConnection() ?? throw new InvalidDataException(error);
            if (!seen.Add((object)joint) || !joint.IsLimitsEnabled ||
                joint.Home != 0 || joint.DesignTimeValue != 0)
                throw new InvalidDataException(error);
            targets[i] = (range, joint);
        }
        return targets;
    }

    private static void CheckValues((Range Range, dynamic Joint)[] targets)
    {
        foreach (var (range, joint) in targets)
            if (joint.Min != range.Min || joint.Max != range.Max)
                throw new InvalidDataException("SWISS_LINEAR_LIMITS_READBACK");
    }
}
