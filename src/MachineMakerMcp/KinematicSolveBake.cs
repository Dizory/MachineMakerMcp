using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public sealed record KinematicClosure(string NodeId, string? ReferenceNodeId = null, double[]? TargetPoint = null,
    double[]? TargetRotation = null, double[]? LocalPoint = null,
    double? DistanceMm = null, double[]? LineDirection = null, double[]? PlaneNormal = null);

public static partial class OsdTools
{
    [McpServerTool(Name = "bake_closed_kinematic_path", ReadOnly = true, Idempotent = true),
     Description("Решает совместные замыкания по заданным командам и готовит подвижное дерево для create_kinematic_draft. " +
        "Один параметр Path управляет осью и всеми ведомыми звеньями. Проверка замыкания после развёртывания XML дискретная.")]
    public static string BakeClosedKinematicPath(
        [Description("Явное дерево рам и осей. Привязанная геометрия допустима в локальных координатах.")] JsonElement definition,
        [Description(ClosureContract)]
        KinematicClosure[] closures,
        [Description("Адреса свободных независимых осей.")] string[] axes,
        [Description("2–32 опорные карты заданных команд. Пропущенные команды сохраняются из предыдущей карты.")]
        Dictionary<string, double>[] waypoints,
        JsonElement? positions = null, int subdivisions = 8, double positionToleranceMm = 0.1,
        double angleToleranceDeg = 0.1, double xmlLinearToleranceMm = 0.01, double xmlRotaryToleranceDeg = 0.01,
        double maxRotaryStepDeg = 45, CancellationToken cancellationToken = default)
    {
        KinematicSolveBake.Validate(waypoints?.Length ?? 0, subdivisions, positionToleranceMm, angleToleranceDeg,
            xmlLinearToleranceMm, xmlRotaryToleranceDeg, maxRotaryStepDeg);
        if (axes == null || waypoints!.Any(w => w == null)) throw new McpException("Invalid axes or waypoints.");
        var tree = KinematicTree.Parse(definition);
        var independent = tree.Nodes.Where(n => n.Address != null)
            .ToDictionary(n => n.Address!, StringComparer.OrdinalIgnoreCase);
        var free = axes.ToHashSet(independent.Comparer);
        var seed = independent.ToDictionary(a => a.Key, a => a.Value.Home, independent.Comparer);
        foreach (var (address, value) in KinematicPoses.ReadPositions(positions, independent)) seed[address] = value;
        var held = seed.Where(a => !free.Contains(a.Key)).ToDictionary(independent.Comparer);
        var goals = waypoints!.Select(waypoint =>
        {
            foreach (var (address, value) in KinematicPoses.ReadPositions(JsonSerializer.SerializeToElement(waypoint), independent))
            {
                if (free.Contains(address) || independent[address].Control == "Indexed" && value != held[address])
                    throw new McpException($"'{address}' cannot be both solved and prescribed, or change indexed stations.");
                held[address] = value;
            }
            return new Dictionary<string, double>(held, held.Comparer);
        }).ToArray();

        var samples = new List<KinematicSolveBake.Sample>();
        for (int i = 0; i <= subdivisions * (goals.Length - 1); i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double path = (double)i / subdivisions;
            int segment = Math.Min((int)path, goals.Length - 2);
            foreach (var (address, firstValue) in goals[segment])
                seed[address] = double.Lerp(firstValue, goals[segment + 1][address], path - segment);
            var pose = KinematicSolve.Run(tree, closures, axes, JsonSerializer.SerializeToElement(seed),
                positionToleranceMm / 10, angleToleranceDeg / 10, 100, cancellationToken);
            if (pose.Status != "converged")
                throw new McpException(FormattableString.Invariant(
                    $"KINEMATIC_CLOSED_PATH_SOLVE: Path={path:G9}; {pose.Reason}; point={pose.PositionErrorMm:G6} mm; angle={pose.AngleErrorDeg:G6} deg"));
            seed = pose.Positions;
            samples.Add(KinematicSolveBake.At(tree, path, seed));
        }

        return KinematicSolveBake.Run(definition, tree, closures, samples, positionToleranceMm, angleToleranceDeg,
            xmlLinearToleranceMm, xmlRotaryToleranceDeg, maxRotaryStepDeg, cancellationToken);
    }
}

internal static class KinematicSolveBake
{
    private const string RootId = "ClosedPathAxis";
    private const string Address = "Path";

    internal sealed record Sample(double Path, Dictionary<string, double> Displacements);

    internal static void Validate(int waypointCount, int subdivisions, double positionTolerance, double angleTolerance,
        double xmlLinearTolerance, double xmlRotaryTolerance, double maxRotaryStep)
    {
        if (waypointCount is < 2 or > 32 || subdivisions is < 1 or > 32 ||
            !Positive(positionTolerance) || !Positive(angleTolerance) || angleTolerance > 180 ||
            !Positive(xmlLinearTolerance) || !Positive(xmlRotaryTolerance) || xmlRotaryTolerance >= 180 ||
            !Positive(maxRotaryStep) || maxRotaryStep >= 180)
            throw new McpException("Invalid closed path size, tolerances or rotary step limit.");

        static bool Positive(double value) => double.IsFinite(value) && value > 0;
    }

    internal static Sample At(KinematicTree tree, double path, Dictionary<string, double> positions) =>
        new(path, KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(positions))
            .Where(p => p.Displacement.HasValue).ToDictionary(p => p.Node.Id, p => p.Displacement!.Value));

    internal static void ValidateTree(JsonElement original, KinematicTree tree)
    {
        if (tree.Nodes.Any(n => n.Kind is "tool" or "workpiece" || n.Image is { Frame: not "local" }) ||
            new[] { "equipment", "toolChange", "assembly", "submachines", "leads", "latheConnectors" }
                .Any(key => original.TryGetProperty(key, out _)))
            throw new McpException("Closed path export requires an explicit tree of fixed frames and motion axes with local images and no machine operation settings.");
    }

    internal static string Run(JsonElement original, KinematicTree tree, KinematicClosure[] closures,
        List<Sample> samples, double positionTolerance, double angleTolerance, double xmlLinearTolerance,
        double xmlRotaryTolerance, double maxRotaryStep, CancellationToken cancellationToken,
        IReadOnlyList<Sample>? referenceSamples = null, double? startTime = null, double? endTime = null)
    {
        ValidateTree(original, tree);

        var definition = JsonNode.Parse(original.GetRawText())!.AsObject();
        var sourceNodes = definition["nodes"]!.AsArray();
        var originalById = sourceNodes.ToDictionary(n => n!["id"]!.GetValue<string>(), n => n!.AsObject());
        var ids = originalById.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!ids.Add(RootId)) throw new McpException($"Closed path export reserves node ID '{RootId}'.");

        var moving = tree.Nodes.Where(n => n.IsMotion).ToArray();
        var nodes = tree.Nodes.Where(n => !n.IsMotion).Select(n => originalById[n.Id].DeepClone()).ToList();
        int frameIndex = 0;
        int active = 0;
        // A visible link can be attached to a moving node's original ID. Its local image frame is preserved.
        foreach (var node in moving)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var values = samples.Select(s => s.Displacements[node.Id]).ToArray();
            if (node.Kind == "rotary")
                for (int i = 1; i < values.Length; i++)
                    if (Math.Abs(values[i] - values[i - 1]) > maxRotaryStep)
                        throw new McpException(FormattableString.Invariant(
                            $"KINEMATIC_CLOSED_PATH_STEP: {node.Id} exceeds {maxRotaryStep:G6} deg at Path={samples[i].Path:G9}."));

            double initial = values[0];
            double[] local = KinematicPoses.JointMatrix(node, initial, false);
            string parent = node.Parent!;
            double[] origin = [local[3], local[7], local[11]];
            var target = new JsonObject { ["id"] = node.Id, ["parent"] = parent };
            if (originalById[node.Id]["image"] is { } image) target["image"] = image.DeepClone();
            if (values.All(value => value == initial))
            {
                target["kind"] = "fixed";
                target["origin"] = JsonSerializer.SerializeToNode(origin);
                target["rotation"] = JsonSerializer.SerializeToNode(Euler(local));
                nodes.Add(target);
                continue;
            }

            active++;
            if (node.Kind == "rotary" && initial != 0)
            {
                string frameId;
                do frameId = $"ClosedFrame{++frameIndex}"; while (!ids.Add(frameId));
                nodes.Add(JsonSerializer.SerializeToNode(new { id = frameId, parent, kind = "fixed", origin, rotation = Euler(local) })!);
                target["parent"] = frameId;
                origin = [0, 0, 0];
            }
            double[][] points = samples.Select((sample, i) => new[] { sample.Path, values[i] - initial }).ToArray();
            double min = points.Min(point => point[1]);
            double max = points.Max(point => point[1]);
            target["kind"] = node.Kind;
            target["origin"] = JsonSerializer.SerializeToNode(origin);
            target["direction"] = JsonSerializer.SerializeToNode(node.Direction);
            target["min"] = min;
            target["max"] = max;
            double xmlTolerance = node.Kind == "rotary" ? xmlRotaryTolerance : xmlLinearTolerance;
            if (referenceSamples != null) xmlTolerance /= 2;
            target["drive"] = JsonSerializer.SerializeToNode(new { source = RootId, xmlTolerance,
                law = new { type = "table", points } });
            nodes.Add(target);
        }

        if (active == 0) throw new McpException("The requested closed path has no moving axis.");
        nodes.Add(JsonSerializer.SerializeToNode(new { id = RootId, parent = "Base", kind = "rotary", address = Address,
            min = 0, max = samples[^1].Path, direction = new[] { 0, 0, 1 }, supportShortestPathRotation = false })!);
        definition["nodes"] = new JsonArray(nodes.ToArray());
        var output = JsonSerializer.SerializeToElement(definition);
        var authored = KinematicTree.Parse(output);
        var approximations = new Dictionary<string, KinematicHarmonicApproximation>();
        var expanded = KinematicDriveExport.Expand(authored, approximations);
        if (!expanded.Nodes.Any(node => node.Drive != null))
            throw new McpException("The selected XML tolerances produce no moving mechanism links.");
        Guid guid = referenceSamples == null ? Guid.Empty :
            new Guid(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(output)).AsSpan(0, 16));
        string machineId = referenceSamples == null ? "ClosedPathPreview" : "MM_" + guid.ToString("N");
        var xml = KinematicXml.Build(expanded, output, machineId, guid, previewOnly: true);

        // Check each knot and three interior points per interval, against the moving XML representation.
        var checks = closures.Select(goal => new ClosureCheck(goal)).ToArray();
        int count = referenceSamples?.Count ?? 4 * (samples.Count - 1) + 1;
        double maxShift = 0, maxTurn = 0;
        string? failedAxis = null;
        double? failedPath = null;
        for (int i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int segment = Math.Min(i / 4, samples.Count - 2);
            double path = referenceSamples?[i].Path ??
                double.Lerp(samples[segment].Path, samples[segment + 1].Path, (i - 4 * segment) / 4d);
            var commands = JsonSerializer.SerializeToElement(new Dictionary<string, double> { [Address] = path });
            var poses = KinematicPoses.Solve(expanded, commands).ToDictionary(p => p.Node.Id);
            foreach (var check in checks) check.Add(path, KinematicSolve.Measure(poses, check.Goal));
            if (referenceSamples == null) continue;
            foreach (var node in moving)
            {
                var local = KinematicPoses.JointMatrix(node, referenceSamples[i].Displacements[node.Id], false);
                var error = KinematicSolve.Measure(poses, new(node.Id, node.Parent, [local[3], local[7], local[11]],
                    Euler(local)));
                double shift = error.PositionErrorMm!.Value, turn = error.AngleErrorDeg!.Value;
                maxShift = Math.Max(maxShift, shift);
                maxTurn = Math.Max(maxTurn, turn);
                if (failedAxis == null && (shift > xmlLinearTolerance || turn > xmlRotaryTolerance))
                {
                    failedAxis = node.Id;
                    failedPath = path;
                }
            }
        }
        bool verified = checks.All(check => (check.MaxPositionErrorMm ?? 0) <= positionTolerance &&
            (check.MaxAngleErrorDeg ?? 0) <= angleTolerance);
        if (referenceSamples != null)
            return JsonSerializer.Serialize(new
            {
                schema = "mm.kinematic-motion-xml/1",
                status = !verified ? "closure_error" : failedAxis != null ? "trajectory_error" : "sampled_within_tolerances",
                definition = verified && failedAxis == null ? output : (JsonElement?)null,
                xml = verified && failedAxis == null ? xml.ToString(SaveOptions.DisableFormatting) : null,
                pathAddress = Address, pathMin = 0, pathMax = samples[^1].Path, startTime, endTime,
                movingAxes = active, knots = samples.Count, sampledOnly = true, verificationSamples = count,
                positionToleranceMm = positionTolerance, angleToleranceDeg = angleTolerance, closures = checks,
                xmlLinearToleranceMm = xmlLinearTolerance, xmlRotaryToleranceDeg = xmlRotaryTolerance,
                maxLocalShiftErrorMm = maxShift, maxLocalRotationErrorDeg = maxTurn, failedAxis, failedPath,
                xmlAxisErrorBounds = approximations.ToDictionary(a => a.Key, a => a.Value.MaximumError),
                requiresExternalCoordination = false
            }, JsonSerializerOptions.Web);
        return JsonSerializer.Serialize(new
        {
            schema = "mm.closed-kinematic-path/1", status = verified ? "sampled_within_tolerances" : "closure_error",
            definition = verified ? output : (JsonElement?)null, pathAddress = Address, pathMin = 0, pathMax = samples[^1].Path,
            movingAxes = active, knots = samples.Count, sampledOnly = true, verificationSamples = count,
            positionToleranceMm = positionTolerance, angleToleranceDeg = angleTolerance, closures = checks,
            xmlAxisErrorBounds = approximations.ToDictionary(a => a.Key, a => a.Value.MaximumError),
            requiresExternalCoordination = false
        }, JsonSerializerOptions.Web);
    }

    private sealed class ClosureCheck(KinematicClosure goal)
    {
        public KinematicClosure Goal { get; } = goal;
        public double? MaxPositionErrorMm { get; private set; }
        public double? MaxAngleErrorDeg { get; private set; }
        public double? MaxPositionErrorPath { get; private set; }
        public double? MaxAngleErrorPath { get; private set; }

        internal void Add(double path, KinematicSolve.ClosureMeasurement measure)
        {
            if (measure.PositionErrorMm is { } position && (MaxPositionErrorMm == null || position > MaxPositionErrorMm))
            {
                MaxPositionErrorMm = position;
                MaxPositionErrorPath = path;
            }
            if (measure.AngleErrorDeg is { } angle && (MaxAngleErrorDeg == null || angle > MaxAngleErrorDeg))
            {
                MaxAngleErrorDeg = angle;
                MaxAngleErrorPath = path;
            }
        }
    }

    internal static double[] Euler(double[] matrix)
    {
        double cosY = double.Hypot(matrix[0], matrix[4]);
        const double degrees = 180 / Math.PI;
        return [degrees * (cosY > 1e-12 ? Math.Atan2(matrix[9], matrix[10]) : Math.Atan2(-matrix[6], matrix[5])),
            degrees * Math.Atan2(-matrix[8], cosY), degrees * (cosY > 1e-12 ? Math.Atan2(matrix[4], matrix[0]) : 0)];
    }
}
