using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public sealed record ArchiveClosureSetup(KinematicClosure[] Closures, string[] Axes,
    JsonElement? InitialPositions = null, double PositionToleranceMm = .001, double AngleToleranceDeg = .01,
    int MaxIterations = 100)
{
    internal JsonElement SolvePose(KinematicTree tree, JsonElement? pose, CancellationToken token)
    {
        if (Axes is not { Length: >= 1 and <= 32 } || Axes.Any(string.IsNullOrWhiteSpace))
            throw new McpException("KINEMATIC_CLOSED_MOTION: expected passive axes.");
        var all = tree.Nodes.Where(n => n.Address != null && n.Drive == null)
            .ToDictionary(n => n.Address!, StringComparer.OrdinalIgnoreCase);
        var passive = Axes.ToHashSet(all.Comparer);
        var start = KinematicPoses.ReadPositions(InitialPositions, all.Where(p => passive.Contains(p.Key)).ToDictionary(all.Comparer));
        foreach (var (address, value) in KinematicPoses.ReadPositions(pose, all)) start[address] = value;
        var result = KinematicSolve.Run(tree, Closures, Axes, JsonSerializer.SerializeToElement(start),
            PositionToleranceMm, AngleToleranceDeg, MaxIterations, token);
        if (result.Status != "converged")
            throw new McpException("KINEMATIC_CLOSED_MOTION: " + result.Status + " " + result.Reason);
        return JsonSerializer.SerializeToElement(result.Positions);
    }
}

public static partial class OsdTools
{
    [McpServerTool(Name = "solve_closed_motion", ReadOnly = true, Idempotent = true),
     Description("Вычисляет позы замкнутого механизма по времени. Интерполирует ведущие команды и продолжает решение пассивных осей из предыдущей позы.")]
    public static string SolveClosedMotion(
        [Description(TreeContract)] JsonElement definition,
        [Description(ClosureContract)] KinematicClosure[] closures,
        [Description("Адреса пассивных осей. Для управления ветвью укажите их начальные значения в initialPositions.")] string[] axes,
        [Description("Опорные {time,positions} ведущих осей. time в секундах.")] JsonElement keyframes,
        [Description("Времена выдачи поз, по возрастанию, в секундах.")] double[] times,
        [Description("Начальные приближения только для пассивных осей. Остальные пассивные берутся из home.")] JsonElement? initialPositions = null,
        double positionToleranceMm = 0.001, double angleToleranceDeg = 0.01, int maxIterations = 100,
        CancellationToken cancellationToken = default) =>
        SolveClosedTimeline(KinematicTree.ForPreview(definition), closures, axes, keyframes, times,
            initialPositions, positionToleranceMm, angleToleranceDeg, maxIterations, cancellationToken);

    internal static string SolveClosedTimeline(KinematicTree tree, KinematicClosure[] closures, string[] axes,
        JsonElement keyframes, double[] times, JsonElement? initialPositions, double positionToleranceMm,
        double angleToleranceDeg, int maxIterations, CancellationToken cancellationToken,
        HashSet<string>? selected = null, string? sourceSha256 = null, int index = 0, JsonElement? editorFixedPose = null)
    {
        if (axes is not { Length: >= 1 and <= 32 } || axes.Any(string.IsNullOrWhiteSpace) ||
            times is not { Length: >= 1 and <= 256 } || times.Any(t => !double.IsFinite(t)) ||
            times.Zip(times.Skip(1)).Any(pair => pair.First >= pair.Second) ||
            keyframes.ValueKind != JsonValueKind.Array || keyframes.GetArrayLength() is < 2 or > 256)
            throw new McpException("KINEMATIC_CLOSED_MOTION: expected passive axes, keyframes and finite strictly increasing times.");

        if ((long)times.Length * tree.Nodes.Length > 20_000)
            throw new McpException("KINEMATIC_CLOSED_MOTION: too many requested node poses.");
        var passive = axes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var independent = tree.Nodes.Where(node => node.Address != null && node.Drive == null)
            .ToDictionary(node => node.Address!, StringComparer.OrdinalIgnoreCase);
        if (passive.Count != axes.Length || passive.Any(axis => !independent.ContainsKey(axis)))
            throw new McpException("KINEMATIC_CLOSED_MOTION: expected distinct independent passive addresses.");
        var seed = KinematicPoses.ReadPositions(initialPositions, independent
            .Where(item => passive.Contains(item.Key)).ToDictionary(independent.Comparer));

        var requested = times.ToHashSet();
        var checkpoints = new SortedSet<double>(times);
        foreach (var keyframe in keyframes.EnumerateArray())
        {
            if (keyframe.ValueKind != JsonValueKind.Object || !keyframe.TryGetProperty("time", out var time) ||
                time.ValueKind != JsonValueKind.Number || !time.TryGetDouble(out double seconds) || !double.IsFinite(seconds))
                throw new McpException("KINEMATIC_CLOSED_MOTION: expected a finite keyframe time.");
            if (seconds <= times[^1]) checkpoints.Add(seconds);
        }

        double[] continuationTimes = checkpoints.ToArray();
        JsonElement[] commands = KinematicTimeline.Sample(tree, keyframes, continuationTimes, axes);
        var frames = new List<object>(times.Length);
        object? failure = null;
        for (int i = 0; i < continuationTimes.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double time = continuationTimes[i];
            var held = KinematicPoses.ReadPositions(commands[i], independent);
            foreach (var (axis, position) in seed) held.Add(axis, position);
            var solution = KinematicSolve.Run(tree, closures, axes, JsonSerializer.SerializeToElement(held),
                positionToleranceMm, angleToleranceDeg, maxIterations, cancellationToken);
            if (solution.Status != "converged")
            {
                failure = new
                {
                    time, requested = requested.Contains(time), solution.Status, solution.Reason, solution.Iterations,
                    solution.PositionErrorMm, solution.AngleErrorDeg, lastConvergedTime = i == 0 ? (double?)null : continuationTimes[i - 1]
                };
                break;
            }

            seed = solution.Positions.Where(item => passive.Contains(item.Key)).ToDictionary(independent.Comparer);
            if (!requested.Contains(time)) continue;
            var nodes = KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(solution.Positions))
                .Where(p => selected == null || selected.Contains(p.Node.Id)).Select(pose => new
            {
                id = pose.Node.Id, pose.Node.Parent, pose.Path, pose.Position, pose.Displacement,
                localMatrix = pose.Local, worldMatrix = pose.World
            }).ToArray();
            frames.Add(new
            {
                time, solution.Positions, solution.AxisPositions, solution.NodePositions,
                solution.Iterations, solution.PositionErrorMm, solution.AngleErrorDeg, nodes
            });
        }

        return JsonSerializer.Serialize(new
        {
            schema = "mm.closed-motion/1", status = failure == null ? "converged" : "not_converged",
            timeUnits = "s", units = "mm", angleUnits = "deg", matrixLayout = "rowMajor", vectorConvention = "column",
            positionToleranceMm, angleToleranceDeg, frames, failure, sourceSha256, index, editorFixedPose
        }, JsonSerializerOptions.Web);
    }
}
