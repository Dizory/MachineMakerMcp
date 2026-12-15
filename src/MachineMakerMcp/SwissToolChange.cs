using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Coordinates in the machine frame. No tool-change path or collision clearance is inferred.
internal sealed record SwissToolChange(decimal X1, decimal Z1, decimal Z2)
{
    internal static readonly SwissToolChange Template = new(40, 0, 200);
    internal const string Invalid = "SWISS_TOOL_CHANGE_INVALID";
    internal const string Outside = "SWISS_TOOL_CHANGE_OUT_OF_RANGE";

    internal string State => FormattableString.Invariant(
        $"X1({X1:0.############################}) Z1({Z1:0.############################}) Z2({Z2:0.############################})");

    internal static SwissToolChange Parse(JsonElement input)
    {
        try
        {
            var value = input.Deserialize<SwissToolChange>(SwissTools.Input) ?? throw new JsonException();
            foreach (var field in input.EnumerateObject())
            {
                var number = field.Value.GetDecimal();
                if (number is < -1_000_000_000 or > 1_000_000_000 ||
                    (double)number != field.Value.GetDouble()) throw new McpException(Invalid);
                // Decimal can silently round a coordinate just outside a travel limit onto the boundary.
                if (!JsonElement.DeepEquals(field.Value, JsonSerializer.SerializeToElement(number)))
                    throw new McpException(Invalid);
            }
            return value;
        }
        catch (JsonException) { throw new McpException(Invalid); }
    }

    internal string[] OutsideLimits(SwissChains chains)
    {
        var outside = new List<string>();
        Check(chains.Lathe7, "X1", X1);
        Check(chains.MainSpindle, "Z1", Z1);
        Check(chains.SubSpindle, "Z2", Z2);
        return outside.ToArray();

        void Check(SwissChainNode[] path, string role, decimal value)
        {
            var node = path.SingleOrDefault(n => n.Role == role);
            if (node is not { Connection: "Linear", Joint: { Units: "mm" } joint } || node.Axis != role)
                throw new McpException("SWISS_READBACK_FAILED");
            if (joint.LimitsEnabled && (!double.IsFinite(joint.Min) || !double.IsFinite(joint.Max) ||
                value < (decimal)joint.Min || value > (decimal)joint.Max))
                outside.Add(role);
        }
    }
}
