using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public sealed record KinematicSolveWaypoint(double[]? TargetPoint = null, double[]? TargetRotation = null,
    Dictionary<string, double>? FixedPositions = null);

public static partial class OsdTools
{
    [McpServerTool(Name = "solve_kinematic_path", ReadOnly = true, Idempotent = true),
     Description("Подобрать последовательность поз с промежуточными пробами при несходимости или превышении шага оси. " +
        "Проверка дискретная. Опорный узел задаёт подвижную систему для проверки замыкания.")]
    public static string SolveKinematicPath(
        [Description(TreeContract)] JsonElement definition,
        [Description("ID искомого узла.")] string nodeId,
        [Description("Адреса независимых непрерывных осей, которые подбирает решатель.")] string[] axes,
        [Description("Опорные точки {targetPoint?,targetRotation?,fixedPositions?}. Цели одинаковых типов во всех точках.")]
        KinematicSolveWaypoint[] waypoints,
        string? referenceNodeId = null, double[]? localPoint = null, JsonElement? positions = null,
        double positionToleranceMm = 0.001, double angleToleranceDeg = 0.01,
        double maxLinearStepMm = 10, double maxRotaryStepDeg = 15,
        int maxSubdivisionDepth = 6, int maxIterations = 100, CancellationToken cancellationToken = default)
    {
        var tree = KinematicTree.ForPreview(definition);
        var result = KinematicSolvePath.Run(tree, nodeId, axes, waypoints, referenceNodeId, localPoint, positions,
            positionToleranceMm, angleToleranceDeg, maxLinearStepMm, maxRotaryStepDeg, maxSubdivisionDepth,
            maxIterations, cancellationToken);
        return JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
    }
}

internal static class KinematicSolvePath
{
    private sealed record Goal(double[]? Point, double[]? Rotation, Dictionary<string, double> FixedPositions);
    private sealed record Sample(int WaypointIndex, double SegmentFraction, double MaxLinearJumpMm,
        double MaxRotaryJumpDeg, double[]? TargetPointMm, double[]? TargetRotationDeg, KinematicSolve.Result Pose);

    internal static object Run(KinematicTree tree, string nodeId, string[] axes, KinematicSolveWaypoint[] waypoints,
        string? referenceNodeId, double[]? localPoint, JsonElement? positions, double positionToleranceMm,
        double angleToleranceDeg, double maxLinearStepMm, double maxRotaryStepDeg,
        int maxSubdivisionDepth, int maxIterations, CancellationToken cancellationToken)
    {
        const int maxAttempts = 1024;
        if (waypoints is not { Length: >= 1 and <= 128 } || axes == null || waypoints.Any(goal => goal == null) ||
            !double.IsFinite(maxLinearStepMm) || maxLinearStepMm <= 0 ||
            !double.IsFinite(maxRotaryStepDeg) || maxRotaryStepDeg <= 0 ||
            maxSubdivisionDepth is < 0 or > 10)
            throw new McpException("Invalid solve path goals, step limits or subdivision depth.");

        var free = axes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var independent = tree.Nodes.Where(n => n.Address != null && n.Drive == null)
            .ToDictionary(n => n.Address!, StringComparer.OrdinalIgnoreCase);
        var seed = KinematicPoses.ReadPositions(positions, independent);
        var held = independent.Values.Where(n => !free.Contains(n.Address!))
            .ToDictionary(n => n.Address!, n => seed.GetValueOrDefault(n.Address!, n.Home), independent.Comparer);

        Goal[] goals = waypoints.Select(waypoint =>
        {
            if (!ValidVector(waypoint.TargetPoint, waypoints[0].TargetPoint) ||
                !ValidVector(waypoint.TargetRotation, waypoints[0].TargetRotation))
                throw new McpException("Every waypoint must specify the same target components as the first.");
            if (waypoint.FixedPositions != null)
                foreach (var (address, value) in KinematicPoses.ReadPositions(
                    JsonSerializer.SerializeToElement(waypoint.FixedPositions), independent))
                {
                    if (free.Contains(address))
                        throw new McpException($"'{address}' cannot be both solved and prescribed at a waypoint.");
                    var axis = independent[address];
                    if (axis.Control == "Indexed" && value != held[address])
                        throw new McpException($"Indexed axis '{address}' cannot change along the path.");
                    held[address] = value;
                }
            return new Goal(waypoint.TargetPoint, waypoint.TargetRotation, new(held, held.Comparer));
        }).ToArray();

        int attempts = 0;
        var samples = new List<Sample>();
        Sample? failedSample = null;
        string? failureReason = null;
        var first = Solve(0, 0, goals[0], seed, null);
        if (first.Pose.Status == "converged")
            samples.Add(first);
        else
        {
            failureReason = "pose_not_converged";
            failedSample = first;
        }
        int completedWaypoints = samples.Count;
        for (int i = 1; i < goals.Length && failureReason == null; i++)
            if (Advance(i, 0, 1, 0))
                completedWaypoints++;

        return new
        {
            schema = "mm.kinematic-solve-path/1", nodeId, referenceNodeId,
            status = failureReason == null ? "sampled_within_tolerances" : "stopped",
            sampledOnly = true, completedWaypoints, waypointCount = goals.Length, attempts,
            maxLinearStepMm, maxRotaryStepDeg, samples, failureReason, failedSample
        };

        bool Advance(int index, double start, double end, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempts >= maxAttempts)
            {
                failureReason = "attempt_limit";
                return false;
            }
            var previous = samples[^1];
            var goal = Interpolate(goals[index - 1], goals[index], end);
            var candidate = Solve(index, end, goal, previous.Pose.Positions, previous);
            bool converged = candidate.Pose.Status == "converged";
            if (converged && candidate.MaxLinearJumpMm <= maxLinearStepMm && candidate.MaxRotaryJumpDeg <= maxRotaryStepDeg)
            {
                samples.Add(candidate);
                return true;
            }
            if (depth < maxSubdivisionDepth)
            {
                double midpoint = (start + end) / 2;
                return Advance(index, start, midpoint, depth + 1) && Advance(index, midpoint, end, depth + 1);
            }
            failedSample = candidate;
            failureReason = converged ? "axis_step_limit" : "pose_not_converged";
            return false;
        }

        Sample Solve(int index, double fraction, Goal goal, Dictionary<string, double> initial, Sample? previous)
        {
            attempts++;
            var commands = new Dictionary<string, double>(initial, independent.Comparer);
            foreach (var (address, value) in goal.FixedPositions)
                commands[address] = value;
            var pose = KinematicSolve.Run(tree, nodeId, axes, goal.Point, goal.Rotation, referenceNodeId,
                localPoint, JsonSerializer.SerializeToElement(commands), positionToleranceMm, angleToleranceDeg,
                maxIterations, cancellationToken);

            double linearJump = 0, rotaryJump = 0;
            if (previous != null)
                foreach (var axis in tree.Nodes.Where(n => n.IsMotion && !tree.Equipment.IsInactive(n.Id)))
                {
                    string id = axis.Id;
                    double jump = Math.Abs(pose.NodePositions[id] - previous.Pose.NodePositions[id]);
                    if (!double.IsFinite(jump))
                        throw new McpException($"Path step for '{id}' exceeds the numeric range.");
                    if (axis.Kind == "linear") linearJump = Math.Max(linearJump, jump);
                    else rotaryJump = Math.Max(rotaryJump, jump);
                }

            return new(index, fraction, linearJump, rotaryJump, goal.Point, goal.Rotation, pose);
        }
    }

    private static bool ValidVector(double[]? vector, double[]? first) => vector == null
        ? first == null : first != null && vector.Length == 3 && vector.All(double.IsFinite);

    private static Goal Interpolate(Goal first, Goal last, double fraction)
    {
        if (fraction == 1) return last;
        double Blend(double a, double b) => a == b ? a : double.Lerp(a, b, fraction);
        double[]? Vector(double[]? a, double[]? b) => a?.Zip(b!, Blend).ToArray();
        return new(Vector(first.Point, last.Point), Vector(first.Rotation, last.Rotation),
            first.FixedPositions.ToDictionary(pair => pair.Key,
                pair => Blend(pair.Value, last.FixedPositions[pair.Key]), first.FixedPositions.Comparer));
    }
}
