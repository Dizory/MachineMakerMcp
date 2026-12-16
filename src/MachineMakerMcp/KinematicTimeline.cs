using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

internal static class KinematicTimeline
{
    // Interpolate only the commanded positions. Evaluating a follower on either
    // side and interpolating those results would erase extrema within a segment.
    internal static JsonElement[] Sample(KinematicTree tree, JsonElement keyframes, double[] times, string[] passiveAxes)
    {
        if (keyframes.ValueKind != JsonValueKind.Array || keyframes.GetArrayLength() is < 2 or > 1024 ||
            times is not { Length: > 0 and <= 4096 } || times.Any(t => !double.IsFinite(t)) ||
            times.Zip(times.Skip(1)).Any(pair => pair.First >= pair.Second))
            throw new McpException("KINEMATIC_TIMELINE: supply ordered finite keyframes and sample times.");
        var passive = passiveAxes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var axes = tree.Nodes.Where(n => n.Address != null && !passive.Contains(n.Address))
            .ToDictionary(n => n.Address!, StringComparer.OrdinalIgnoreCase);
        var positions = axes.ToDictionary(pair => pair.Key, pair => pair.Value.Home, axes.Comparer);
        var knots = new List<(double Time, Dictionary<string, double> Commands)>();
        foreach (var frame in keyframes.EnumerateArray())
        {
            var fields = KinematicTree.Fields(frame, "keyframe", "time", "positions");
            if (fields["time"].ValueKind != JsonValueKind.Number || !fields["time"].TryGetDouble(out double seconds) ||
                !double.IsFinite(seconds) || seconds < 0 || knots.Count > 0 && seconds <= knots[^1].Time ||
                fields["positions"].ValueKind != JsonValueKind.Object)
                throw new McpException("KINEMATIC_TIMELINE: expected strictly increasing nonnegative time and positions.");
            foreach (var (address, value) in KinematicPoses.ReadPositions(fields["positions"], axes))
            {
                if (knots.Count != 0 && value != positions[address] &&
                    (axes[address].Control == "Indexed" || axes[address].Stations != null))
                    throw new McpException("KINEMATIC_TIMELINE_INDEXED: " + address);
                positions[address] = value;
            }
            knots.Add((seconds, new(positions, axes.Comparer)));
        }
        if (times[0] < knots[0].Time || times[^1] > knots[^1].Time)
            throw new McpException("KINEMATIC_TIMELINE: sample outside keyframe interval.");
        var result = new JsonElement[times.Length];
        int segment = 0;
        for (int i = 0; i < times.Length; i++)
        {
            double t = times[i];
            while (t > knots[segment + 1].Time) segment++;
            var (start, from) = knots[segment];
            var (end, to) = knots[segment + 1];
            double fraction = (t - start) / (end - start);
            foreach (string address in axes.Keys)
                positions[address] = t == start ? from[address] : t == end ? to[address] :
                    double.Lerp(from[address], to[address], fraction);
            result[i] = JsonSerializer.SerializeToElement(positions);
        }
        return result;
    }
}

public static partial class OsdTools
{
    [McpServerTool(Name = "sample_archive_motion", ReadOnly = true, Idempotent = true),
     Description("Вычислить движение из сохранённого в .mma/.mmm определения MCP без вспомогательных осей. Передайте keyframes=[{time:0,positions:{X:0}},{time:2,positions:{X:10}}] и times=[0,1,2] в секундах. Сначала интерполируются входы, затем вычисляются законы ведомых осей. Отсутствующие команды сохраняются, начальные берутся из home. Координаты вращения непрерывные, без приведения к кратчайшему пути.")]
    public static async Task<string> SampleArchiveMotion(string path, string sourceSha256, JsonElement keyframes,
        double[] times, CancellationToken cancellationToken, int index = 0, string[]? nodeIds = null)
    {
        var data = await AssemblyArchive.Load(path, cancellationToken, Path.GetExtension(path).Equals(".mmm", StringComparison.OrdinalIgnoreCase));
        return data.SampleMotion(sourceSha256, index, keyframes, times, nodeIds, cancellationToken);
    }
}

internal sealed partial class AssemblyArchive
{
    internal string SampleMotion(string sha, int index, JsonElement keyframes, double[] times, string[]? nodeIds,
        CancellationToken token)
    {
        var source = SourceFor(sha, index, out _);
        var tree = source.PreviewTree();
        var selected = nodeIds?.ToHashSet(StringComparer.Ordinal);
        if (selected != null && (selected.Count == 0 || selected.Count != nodeIds!.Length ||
            !selected.IsSubsetOf(tree.Nodes.Select(n => n.Id)))) throw Error("TIMELINE_NODES");
        if (times == null || (long)times.Length * (selected?.Count ?? tree.Nodes.Length) > 20000 ||
            (long)times.Length * tree.Nodes.Length > 250000) throw Error("TIMELINE_SIZE");
        if (source.ClosedMotion is { } config)
            return OsdTools.SolveClosedTimeline(tree, config.Closures, config.Axes, keyframes, times,
                config.InitialPositions, config.PositionToleranceMm, config.AngleToleranceDeg, config.MaxIterations,
                token, selected, digest, index, source.FixedPose);
        var coupling = source.CoupledDrives is { } laws ? new KinematicCoupledDrive.Evaluator(tree, laws, token) : null;
        var commands = KinematicTimeline.Sample(tree, keyframes, times, coupling?.PassiveAddresses ?? []);
        var frames = commands.Select((input, i) =>
        {
            token.ThrowIfCancellationRequested();
            var requested = coupling?.Evaluate(input);
            var nodes = KinematicPoses.Solve(tree, requested?.Positions ?? input).Where(p => selected == null || selected.Contains(p.Node.Id))
                .Select(p => new { id = p.Node.Id, p.Node.Parent, p.Node.Kind, p.Position, p.Displacement,
                    localMatrix = p.Local, worldMatrix = p.World }).ToArray();
            return new { time = times[i], positions = input, coupledPositions = requested?.Derived, nodes };
        });
        return JsonSerializer.Serialize(new
        {
            schema = "mm.archive-motion/1", sourceSha256 = digest, index, scope = "authoredMechanism",
            motion = "authoredLaws", matrixLayout = "rowMajor", vectorConvention = "column", timeUnits = "s",
            units = "mm", angleUnits = "deg", editorFixedPose = source.FixedPose, frames
        }, Json);
    }
}
