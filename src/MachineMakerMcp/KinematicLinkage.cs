using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private const string ClosureContract =
        "От 1 до 16 условий {nodeId,referenceNodeId?,localPoint?,targetPoint?,targetRotation?,distanceMm?,lineDirection?,planeNormal?}. " +
        "Все векторы имеют три компоненты. localPoint задана на узле, цель в подвижной раме referenceNodeId или в мире. " +
        "targetPoint задаёт точку (мм), с distanceMm — центр сферы, с lineDirection — точку прямой, с planeNormal — точку плоскости. " +
        "Используйте только один из этих модификаторов. targetRotation — углы [rx,ry,rz] в градусах.";

    [McpServerTool(Name = "solve_closed_kinematics", ReadOnly = true, Idempotent = true),
     Description("Замкнуть несколько кинематических ветвей в произвольной позе без траектории. " +
        "Передайте positions с любым числом независимых команд и начальными приближениями пассивных осей.")]
    public static string SolveClosedKinematics(
        [Description(TreeContract)] JsonElement definition,
        [Description(ClosureContract)] KinematicClosure[] closures,
        [Description("Адреса пассивных осей, подбираемых решателем. Пустой массив только измеряет невязки.")] string[] axes,
        JsonElement? positions = null, double positionToleranceMm = 0.001, double angleToleranceDeg = 0.01,
        int maxIterations = 100, CancellationToken cancellationToken = default)
    {
        var tree = KinematicTree.ForPreview(definition);
        var pose = KinematicSolve.Run(tree, closures, axes, positions, positionToleranceMm, angleToleranceDeg,
            maxIterations, cancellationToken);
        var commands = JsonSerializer.SerializeToElement(pose.Positions);
        var frames = KinematicPoses.Solve(tree, commands).ToDictionary(p => p.Node.Id);
        var measurements = closures.Select(goal =>
        {
            var m = KinematicSolve.Measure(frames, goal);
            return new { goal, achievedPointMm = m.Point, m.PositionErrorMm, m.AngleErrorDeg,
                withinTolerance = (m.PositionErrorMm ?? 0) <= positionToleranceMm &&
                                  (m.AngleErrorDeg ?? 0) <= angleToleranceDeg };
        });
        return JsonSerializer.Serialize(new
        {
            schema = "mm.closed-pose/1", pose.Status, pose.Reason, pose.Iterations,
            pose.PositionErrorMm, pose.AngleErrorDeg, positionToleranceMm, angleToleranceDeg,
            pose.Positions, pose.AxisPositions, pose.NodePositions, measurements,
            previewArguments = pose.Status == "converged" ? new { definition, positions = commands } : null,
            requiresExternalCoordination = true
        }, JsonSerializerOptions.Web);
    }

    [McpServerTool(Name = "compile_kinematic_linkage", ReadOnly = true, Idempotent = true),
     Description("Построить XML-приводы пассивных звеньев от реального адреса ведущей оси на всём её конечном ходе. " +
        "Готовит definition для create_kinematic_draft без задания пути. Замыкание проверяется в дискретных позах.")]
    public static string CompileKinematicLinkage(
        [Description("Явное дерево с nodes. Начальная ветвь решения задаётся позой home.")] JsonElement definition,
        [Description(ClosureContract)] KinematicClosure[] closures,
        [Description("Адрес независимой ведущей оси, сохраняемый в XML.")] string masterAxis,
        [Description("Адреса непрерывных пассивных осей, переводимых в ведомые.")] string[] axes,
        int intervals = 32, double positionToleranceMm = 0.1, double angleToleranceDeg = 0.1,
        double xmlLinearToleranceMm = 0.01, double xmlRotaryToleranceDeg = 0.01, double maxRotaryStepDeg = 45,
        CancellationToken cancellationToken = default)
    {
        KinematicSolveBake.Validate(2, 1, positionToleranceMm, angleToleranceDeg, xmlLinearToleranceMm,
            xmlRotaryToleranceDeg, maxRotaryStepDeg);
        if (intervals is < 2 or > 256 || axes is not { Length: > 0 } || string.IsNullOrWhiteSpace(masterAxis))
            throw new McpException("Specify masterAxis, passive axes and 2–256 intervals.");
        var tree = KinematicTree.Parse(definition);
        var byId = tree.Nodes.ToDictionary(n => n.Id);
        var master = tree.Nodes.SingleOrDefault(n => masterAxis.Equals(n.Address, StringComparison.OrdinalIgnoreCase));
        if (master == null || tree.Equipment.IsInactive(master.Id) || master.Unlimited || master.Min >= master.Max ||
            master.Stations != null || master.Control == "Indexed" || master.ShortestPath == true ||
            master.Design < master.Min || master.Design > master.Max || axes.Contains(masterAxis, StringComparer.OrdinalIgnoreCase))
            throw new McpException("KINEMATIC_LINKAGE_MASTER: expected an active continuous axis with finite travel containing its design position and no shortest-path wrapping.");
        var home = Solve(master.Home, null);
        var passive = tree.Nodes.Where(n => n.Address != null && axes.Contains(n.Address, StringComparer.OrdinalIgnoreCase)).ToArray();
        var passiveIds = passive.Select(n => n.Id).ToHashSet();
        if (tree.Nodes.Any(n => n.Drive != null && passiveIds.Contains(n.Drive.RootId)))
            throw new McpException("KINEMATIC_LINKAGE_CASCADE: a passive command already controls another drive.");
        var affected = new HashSet<string>();
        foreach (var node in tree.Nodes)
        {
            if (passiveIds.Contains(node.Id) || node.Parent != null && affected.Contains(node.Parent)) affected.Add(node.Id);
            if (affected.Contains(node.Id) && node.Image is { Frame: not "local" })
                throw new McpException("KINEMATIC_LINKAGE_LOCAL_IMAGE: " + node.Id);
        }

        // Motion upstream of both ends cancels in the relative frame. All other
        // variable commands must be accounted for, even when they are zero at home.
        var involved = new HashSet<string>();
        foreach (var goal in closures)
        {
            var branch = Ancestors(goal.NodeId);
            branch.SymmetricExceptWith(Ancestors(goal.ReferenceNodeId));
            foreach (var id in branch)
            {
                var joint = byId[id];
                if (!joint.IsMotion) continue;
                var root = byId[joint.Drive?.RootId ?? joint.Id];
                if (root.Min == root.Max) continue;
                if (root.Id != master.Id && !passiveIds.Contains(root.Id))
                    throw new McpException("KINEMATIC_LINKAGE_MULTIPLE_INPUTS: use solve_closed_kinematics for " + root.Address);
                involved.Add(root.Id);
            }
        }
        if (!involved.Contains(master.Id) || !passiveIds.IsSubsetOf(involved))
            throw new McpException("KINEMATIC_LINKAGE_UNUSED_AXIS");

        var grid = Enumerable.Range(0, intervals + 1).Select(i => double.Lerp(master.Min, master.Max, (double)i / intervals))
            .Append(master.Min).Append(master.Max).Append(master.Home).Append(master.Design).Distinct().Order().ToArray();
        var solutions = new Dictionary<string, double>[grid.Length];
        int center = Array.IndexOf(grid, master.Home);
        solutions[center] = home;
        foreach (int direction in new[] { -1, 1 })
            for (int i = center + direction; i >= 0 && i < grid.Length; i += direction)
            {
                var previous = solutions[i - direction];
                solutions[i] = Solve(grid[i], previous);
                foreach (var node in passive.Where(n => n.Kind == "rotary"))
                {
                    double step = node.Displacement(solutions[i][node.Address!]) - node.Displacement(previous[node.Address!]);
                    if (Math.Abs(step) > maxRotaryStepDeg)
                        throw new McpException(FormattableString.Invariant($"KINEMATIC_LINKAGE_STEP: {node.Id} at {grid[i]:G9}"));
                }
            }

        var output = JsonNode.Parse(definition.GetRawText())!.AsObject();
        var nodes = output["nodes"]!.AsArray();
        var originals = nodes.ToDictionary(n => n!["id"]!.GetValue<string>(), n => n!.AsObject());
        var ids = originals.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        int nextId = 0;
        foreach (var node in passive)
        {
            var item = originals[node.Id];
            var values = solutions.Select(s => node.Displacement(s[node.Address!])).ToArray();
            double baseline = values[Array.IndexOf(grid, master.Design)];
            // Driven motion subtracts its value at master.Design. Keep the
            // original CAD reference by factoring out that constant pose.
            if (baseline != 0)
            {
                string mount;
                do mount = "LinkageMount" + ++nextId; while (!ids.Add(mount));
                var local = KinematicPoses.JointMatrix(node with { Origin = [0, 0, 0] }, baseline, false);
                var frame = new JsonObject { ["id"] = mount, ["kind"] = "fixed", ["parent"] = node.Parent,
                    ["rotation"] = JsonSerializer.SerializeToNode(KinematicSolveBake.Euler(local)) };
                if (node.Kind == "linear")
                    frame["origin"] = JsonSerializer.SerializeToNode(new[] { local[3], local[7], local[11] });
                else if (item["origin"] is { } origin)
                {
                    frame["origin"] = origin.DeepClone();
                    item.Remove("origin");
                }
                nodes.Add(frame);
                item["parent"] = mount;
            }
            foreach (string key in new[] { "parameterId", "address", "channel", "home", "design", "control", "increment",
                "priority", "order", "hasBrake", "rapidFeed", "scale", "unlimited", "supportShortestPathRotation" })
                item.Remove(key);
            item["min"] = values.Min();
            item["max"] = values.Max();
            item["drive"] = JsonSerializer.SerializeToNode(new
            {
                source = master.Id, xmlTolerance = node.Kind == "linear" ? xmlLinearToleranceMm : xmlRotaryToleranceDeg,
                law = new { type = "table", points = grid.Select((v, i) => new[] { v, values[i] }) }
            });
        }

        var result = JsonSerializer.SerializeToElement(output);
        var authored = KinematicTree.Parse(result);
        var approximations = new Dictionary<string, KinematicHarmonicApproximation>();
        var expanded = KinematicDriveExport.Expand(authored, approximations);
        _ = KinematicXml.Build(expanded, result, "LinkagePreview", Guid.Empty, previewOnly: true);
        int count = 4 * (grid.Length - 1) + 1;
        double maxPosition = 0, maxAngle = 0;
        double? worstCommand = null;
        double worst = 0;
        for (int i = 0; i < count; ++i)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int segment = Math.Min(i / 4, grid.Length - 2);
            double value = double.Lerp(grid[segment], grid[segment + 1], (i - 4 * segment) / 4d);
            var positions = JsonSerializer.SerializeToElement(new Dictionary<string, double> { [master.Address!] = value });
            var poses = KinematicPoses.Solve(expanded, positions).ToDictionary(p => p.Node.Id);
            foreach (var goal in closures)
            {
                var m = KinematicSolve.Measure(poses, goal);
                double mm = m.PositionErrorMm ?? 0, deg = m.AngleErrorDeg ?? 0;
                maxPosition = Math.Max(maxPosition, mm);
                maxAngle = Math.Max(maxAngle, deg);
                double factor = Math.Max(mm / positionToleranceMm, deg / angleToleranceDeg);
                if (factor > worst) { worst = factor; worstCommand = value; }
            }
        }
        bool verified = maxPosition <= positionToleranceMm && maxAngle <= angleToleranceDeg;
        return JsonSerializer.Serialize(new
        {
            schema = "mm.linkage/1", status = verified ? "sampled_within_tolerances" : "closure_error",
            masterAxis = master.Address, master.Min, master.Max, master.Home,
            passiveAxes = passive.Select(n => new { n.Id, originalAddress = n.Address }),
            knots = grid.Length, sampledOnly = true, verificationSamples = count, worstCommand,
            maximumPositionErrorMm = maxPosition, maximumAngleErrorDeg = maxAngle,
            xmlAxisErrorBounds = approximations.ToDictionary(a => a.Key, a => a.Value.MaximumError),
            definition = verified ? result : (JsonElement?)null
        }, JsonSerializerOptions.Web);

        HashSet<string> Ancestors(string? id)
        {
            var set = new HashSet<string>();
            while (id != null && set.Add(id)) id = byId[id].Parent;
            return set;
        }

        Dictionary<string, double> Solve(double value, Dictionary<string, double>? previous)
        {
            var seed = previous == null ? new Dictionary<string, double>() : new(previous);
            seed[master.Address!] = value;
            var pose = KinematicSolve.Run(tree, closures, axes, JsonSerializer.SerializeToElement(seed),
                positionToleranceMm / 100, angleToleranceDeg / 100, 150, cancellationToken);
            if (pose.Status != "converged")
                throw new McpException(FormattableString.Invariant(
                    $"KINEMATIC_LINKAGE_SOLVE: {master.Address}={value:G9}, {pose.Reason}, mm={pose.PositionErrorMm:G6}, deg={pose.AngleErrorDeg:G6}"));
            return pose.Positions;
        }
    }
}
