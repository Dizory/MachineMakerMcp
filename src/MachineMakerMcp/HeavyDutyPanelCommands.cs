using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    public sealed record HeavyDutyFollowState(double RequestedJ2, double RequestedJ3);

    [McpServerTool(Name = "apply_heavy_duty_panel_command", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Применить панельную команду J2/J3 штатного Robot6AxesHeavyDuty. " +
        "definition берётся из archiveArguments. actualJ2 и actualJ3 — текущие координаты. " +
        "Передавайте followState из предыдущего ответа при непрерывной серии команд; после внешнего изменения позы начните новую серию.")]
    public static string ApplyHeavyDutyPanelCommand(JsonElement definition, double actualJ2, double actualJ3,
        double? commandJ2 = null, double? commandJ3 = null, HeavyDutyFollowState? followState = null)
    {
        var tree = KinematicTree.Parse(definition);
        var nodes = tree.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        if (!ArchiveGraph.IsSpecializedRobot(tree) ||
            !nodes.TryGetValue("Joint2", out var j2) || !nodes.TryGetValue("Joint3", out var j3) ||
            !nodes.TryGetValue("Joint2_1", out var first) || first.Parent != j2.Id ||
            !nodes.TryGetValue("Joint2_2", out var second) || second.Parent != first.Id || j3.Parent != j2.Id ||
            first.Address != "AuxJoint2_1" || second.Address != "AuxJoint2_2" ||
            first.Direction.Zip(j2.Direction, (a, b) => a * b).Sum() < 1 - 1e-10)
            throw new McpException("MMM_HEAVY_DUTY_COMMAND: expected Robot6AxesHeavyDuty archiveArguments.definition.");

        if (j2.Address == null || j3.Address == null || commandJ2 == null && commandJ3 == null ||
            !new[] { actualJ2, actualJ3, commandJ2 ?? 0, commandJ3 ?? 0,
                followState?.RequestedJ2 ?? 0, followState?.RequestedJ3 ?? 0 }.All(double.IsFinite))
            throw new McpException("MMM_HEAVY_DUTY_COMMAND: specify finite actual coordinates and at least one command.");

        double nextJ2 = commandJ2 ?? actualJ2;
        double nextJ3;
        HeavyDutyFollowState state;
        if (commandJ3.HasValue)
        {
            nextJ3 = commandJ3.Value;
            state = new(nextJ2, nextJ3);
        }
        else
        {
            var previous = followState ?? new(actualJ2, actualJ3);
            // The first auxiliary joint has unit scale and reverses the
            // J3 rotation in the native archive.
            double rate = j2.Scale / j3.Scale;
            double requested = Math.FusedMultiplyAdd(rate, nextJ2 - previous.RequestedJ2, previous.RequestedJ3);
            if (!double.IsFinite(requested))
                throw new McpException("MMM_HEAVY_DUTY_COMMAND: computed position exceeds the numeric range.");
            nextJ3 = j3.Unlimited ? requested : Math.Clamp(requested, Math.Min(j3.Min, actualJ3), Math.Max(j3.Max, actualJ3));
            state = new(nextJ2, requested);
        }

        return JsonSerializer.Serialize(new
        {
            positions = new Dictionary<string, double> { [j2.Address] = nextJ2, [j3.Address] = nextJ3 },
            followState = state
        }, JsonSerializerOptions.Web);
    }
}
