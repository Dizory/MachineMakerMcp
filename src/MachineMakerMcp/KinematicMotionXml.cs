using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "export_kinematic_motion_xml", ReadOnly = true, Idempotent = true),
     Description("Преобразует заданную траекторию механизма в исполняемый XML с одним адресом Path от 0 до 1. " +
         "Поддерживает нелинейные приводы, несколько ведущих команд и необязательные условия closedMotion. " +
         "Проверка относительно исходных поз и замыканий выполняется в опорных и промежуточных точках.")]
    public static string ExportKinematicMotionXml(
        [Description(TreeContract)] JsonElement definition,
        [Description("2–32 опорных кадра {time,positions}. time в секундах.")] JsonElement keyframes,
        [Description("Допуск сдвига подвижного узла относительно исходного родителя, мм.")] double xmlLinearToleranceMm,
        [Description("Допуск поворота подвижного узла относительно исходного родителя, градусы.")] double xmlRotaryToleranceDeg,
        [Description("Условия замыкания и начальные значения пассивных осей, как при создании проекта.")] ArchiveClosureSetup? closedMotion = null,
        [Description("Количество интервалов аппроксимации между соседними ключами, от 1 до 32.")] int subdivisions = 8,
        double maxRotaryStepDeg = 45, CancellationToken cancellationToken = default)
    {
        int keyCount = keyframes.ValueKind == JsonValueKind.Array ? keyframes.GetArrayLength() : 0;
        double positionTolerance = closedMotion?.PositionToleranceMm ?? xmlLinearToleranceMm;
        double angleTolerance = closedMotion?.AngleToleranceDeg ?? xmlRotaryToleranceDeg;
        KinematicSolveBake.Validate(keyCount, subdivisions, positionTolerance, angleTolerance,
            xmlLinearToleranceMm, xmlRotaryToleranceDeg, maxRotaryStepDeg);
        var tree = KinematicTree.Parse(definition);
        KinematicSolveBake.ValidateTree(definition, tree);
        if (tree.Nodes.Any(n => n.IsMotion && (n.OriginExpressions != null || n.ClampId.HasValue)))
            throw MotionXmlError("TREE", "Motion axes with parameterized origins or clamps cannot be frozen into a trajectory.");

        var axes = closedMotion?.Axes ?? [];
        if (closedMotion != null && (axes.Length is < 1 or > 32 || axes.Any(string.IsNullOrWhiteSpace)))
            throw MotionXmlError("INPUT", "closedMotion requires passive axis addresses.");
        var passive = axes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var passiveNodes = tree.Nodes.Where(n => n.Drive == null && n.Address != null && passive.Contains(n.Address))
            .ToDictionary(n => n.Address!, StringComparer.OrdinalIgnoreCase);
        if (passiveNodes.Count != axes.Length)
            throw MotionXmlError("INPUT", "Expected distinct independent passive addresses.");
        var seed = KinematicPoses.ReadPositions(closedMotion?.InitialPositions, passiveNodes);

        var keys = keyframes.EnumerateArray().Select(frame =>
        {
            if (frame.ValueKind != JsonValueKind.Object || !frame.TryGetProperty("time", out var value) ||
                value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double time) || !double.IsFinite(time) || time < 0)
                throw MotionXmlError("INPUT", "Expected a finite nonnegative keyframe time.");
            return time;
        }).ToArray();
        int stepsPerKey = 4 * subdivisions;
        int count = 1 + stepsPerKey * (keys.Length - 1);
        if ((long)count * tree.Nodes.Length > 250_000)
            throw MotionXmlError("SIZE", "Reduce subdivisions or split the trajectory.");
        var times = new double[count];
        for (int i = 0; i < count - 1; i++)
        {
            int segment = i / stepsPerKey;
            times[i] = double.Lerp(keys[segment], keys[segment + 1], (double)(i % stepsPerKey) / stepsPerKey);
        }
        times[^1] = keys[^1];
        var commands = KinematicTimeline.Sample(tree, keyframes, times, axes);
        double duration = times[^1] - times[0];
        var samples = new List<KinematicSolveBake.Sample>();
        var reference = new List<KinematicSolveBake.Sample>();
        var rotary = tree.Nodes.Where(n => n.Kind == "rotary").ToArray();
        foreach (var (time, i) in times.Select((value, index) => (value, index)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            double path = (time - times[0]) / duration;
            if (i != 0 && path <= reference[^1].Path)
                throw MotionXmlError("RANGE", "Sampling times are too close to distinguish on the normalized Path axis.");
            var positions = commands[i].Deserialize<Dictionary<string, double>>()!;
            if (closedMotion != null)
            {
                foreach (var (address, value) in seed) positions.Add(address, value);
                var solved = KinematicSolve.Run(tree, closedMotion.Closures, axes, JsonSerializer.SerializeToElement(positions),
                    Math.Min(positionTolerance, xmlLinearToleranceMm) / 10,
                    Math.Min(angleTolerance, xmlRotaryToleranceDeg) / 10, closedMotion.MaxIterations, cancellationToken);
                if (solved.Status != "converged")
                    throw MotionXmlError("SOLVE", FormattableString.Invariant(
                        $"time={time:G17}; {solved.Reason}; point={solved.PositionErrorMm:G6} mm; angle={solved.AngleErrorDeg:G6} deg"));
                positions = solved.Positions;
                seed = positions.Where(pair => passive.Contains(pair.Key)).ToDictionary(passiveNodes.Comparer);
            }
            var sample = KinematicSolveBake.At(tree, path, positions);
            if (i > 0)
                foreach (var axis in rotary)
                    if (Math.Abs(sample.Displacements[axis.Id] - reference[^1].Displacements[axis.Id]) > maxRotaryStepDeg)
                        throw MotionXmlError("STEP", FormattableString.Invariant(
                            $"{axis.Id} exceeds {maxRotaryStepDeg:G6} deg at time={time:G17}."));
            reference.Add(sample);
            if (i % 4 == 0) samples.Add(sample);
        }

        return KinematicSolveBake.Run(definition, tree, closedMotion?.Closures ?? [], samples,
            positionTolerance, angleTolerance, xmlLinearToleranceMm, xmlRotaryToleranceDeg, maxRotaryStepDeg,
            cancellationToken, reference, times[0], times[^1]);
    }

    private static McpException MotionXmlError(string code, string details) =>
        new($"KINEMATIC_MOTION_XML_{code}: {details}");
}
