using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Optional writes to a new Type A skeleton. Never derive them from expectedAxes.
internal sealed class SwissLinearLimits
{
    private sealed record Range(string Role, double Min, double Max);
    private readonly Range[] ranges;

    private SwissLinearLimits(Range[] ranges) => this.ranges = ranges;

    internal bool IncludesY2 => ranges.Any(row => row.Role == "Y2");

    internal (double Min, double Max) OrDefault(string role, double min, double max) =>
        ranges.SingleOrDefault(range => range.Role == role) is { } range ? (range.Min, range.Max) : (min, max);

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
            // Compare JSON numbers before accepting a value already rounded to Double.
            // DeepEquals treats 20, 20.0 and 2e1 alike, but distinguishes 20.000000000000001.
            return SwissWorker.ExactJointValue(value) &&
                JsonElement.DeepEquals(row.GetProperty(field), JsonSerializer.SerializeToElement(value));
        }
    }

    private const string ConnectionError = "SWISS_LINEAR_LIMITS_CONNECTION";
    private const string ReadbackError = "SWISS_LINEAR_LIMITS_READBACK";

    internal static bool IsWorkerError(string code) => code is ConnectionError or ReadbackError;

    internal void VerifyChains(SwissChains chains)
    {
        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var range in ranges)
        {
            // Check every occurrence before any reduction to a dictionary by role.
            bool shared = range.Role is "X1" or "Y1";
            CheckPath(chains.Lathe7, range, shared);
            CheckPath(chains.Axial11, range, shared);
            CheckPath(chains.MainSpindle, range, range.Role == "Z1");
            CheckPath(chains.SubSpindle, range, range.Role is "X2" or "Z2");
            CheckPath(chains.Y2, range, range.Role == "Y2");
        }

        void CheckPath(SwissChainNode[]? path, Range range, bool required)
        {
            string role = range.Role;
            int count = path?.Count(n => n?.Role == role || n?.Axis == role) ?? 0;
            if (count != (required ? 1 : 0)) throw new McpException(ReadbackError);
            if (!required) return;

            string parent = role switch { "X1" => "Y1", "Z2" => "X2", _ => "Base" };
            int index = parent == "Base" ? 1 : 2;
            if (path == null || path.Length <= index || path[0]?.Role != "Base" ||
                path[index - 1]?.Role != parent || role == "Y2" && path.Length != 2 ||
                path[index] is not { Connection: "Linear", Joint: { Units: "mm", LimitsEnabled: true,
                    Home: 0, Design: 0, Scale: 1, Inverted: false } joint } node ||
                node.Role != role || node.Axis != role || joint.Min != range.Min || joint.Max != range.Max ||
                !MatchesTypeADirection(role, joint.DirectionInBaseAtHome))
                throw new McpException(ReadbackError);

            for (int i = 0; i <= index; i++)
            {
                var current = path[i];
                if (!Guid.TryParse(current.Guid, out var guid) || guid == Guid.Empty ||
                    (ids.TryGetValue(current.Role, out var previous) ? guid != previous : ids.ContainsValue(guid)))
                    throw new McpException(ReadbackError);
                ids[current.Role] = guid;
            }
        }
    }

    // Only the new Type A (X2 - Y) skeleton at zero Home and Design, never imported machines.
    private static bool MatchesTypeADirection(string role, double[]? direction)
    {
        if (direction is not [var x, var y, var z]) return false;
        static bool Near(double value, double expected) => Math.Abs(value - expected) <= 1e-8;
        return role switch
        {
            "X1" or "Y2" => Near(x, 1) && Near(y, 0) && Near(z, 0),
            "Y1" or "X2" => Near(x, 0) && Near(y, 1) && Near(z, 0),
            "Z1" or "Z2" => Near(x, 0) && Near(y, 0) && Near(z, -1),
            _ => false
        };
    }

    internal void VerifyXml(XElement machine)
    {
        var parameters = OsdTools.ReadSwissAxisParameters(machine, requireLinearSettings: true);
        foreach (var range in ranges)
        {
            var axis = parameters.Single(p => p.Axis == range.Role);
            if (axis.Status != "ok" || axis.Min != range.Min || axis.Max != range.Max || axis.InitialValue != 0)
                throw new McpException(ReadbackError);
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
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var targets = new (Range, dynamic)[ranges.Length];
        for (int i = 0; i < ranges.Length; i++)
        {
            var range = ranges[i];
            dynamic node = resolveNode(range.Role) ?? throw new InvalidDataException(ConnectionError);
            if (node.GetIncomingConnectionType().ToString() != "Linear" ||
                (string?)node.AxisParameters?.Address != range.Role)
                throw new InvalidDataException(ConnectionError);
            dynamic joint = node.GetIncomingMovableConnection() ?? throw new InvalidDataException(ConnectionError);
            if (!seen.Add((object)joint) || !joint.IsLimitsEnabled ||
                joint.Home != 0 || joint.DesignTimeValue != 0)
                throw new InvalidDataException(ConnectionError);
            targets[i] = (range, joint);
        }
        return targets;
    }

    private static void CheckValues((Range Range, dynamic Joint)[] targets)
    {
        foreach (var (range, joint) in targets)
            if (joint.Min != range.Min || joint.Max != range.Max)
                throw new InvalidDataException(ReadbackError);
    }
}
