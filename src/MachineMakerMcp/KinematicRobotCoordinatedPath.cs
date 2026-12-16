using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "solve_robot_layout_path", ReadOnly = true, Idempotent = true),
     Description("Подобрать согласованные команды робота, рельса и позиционера из generate_robot_layout " +
        "для последовательности поз TCP в системе Workpiece. Без позиционера цель задаётся в мировой системе.")]
    public static string SolveRobotLayoutPath(
        [Description("draftArguments.definition из generate_robot_layout.")] JsonElement definition,
        [Description("Цели {targetPoint?,targetRotation?,fixedPositions?}. Координаты в мм, углы XYZ в градусах.")]
        KinematicSolveWaypoint[] waypoints,
        [Description("Независимые непрерывные оси для подбора. По умолчанию используются доступные оси обеих цепей.")]
        string[]? axes = null,
        [Description("Начальные команды и фиксированные команды осей. По умолчанию используются home.")]
        JsonElement? positions = null,
        double positionToleranceMm = 0.001, double angleToleranceDeg = 0.01,
        double maxLinearStepMm = 10, double maxRotaryStepDeg = 15,
        int maxSubdivisionDepth = 6, int maxIterations = 100, CancellationToken cancellationToken = default)
    {
        waypoints ??= [];
        var tree = KinematicTree.ForPreview(definition);
        var nodes = tree.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        if (tree.Group != "Robot" || !nodes.TryGetValue("TCP", out var tcp) || tcp.Kind != "tool")
            throw new McpException("KINEMATIC_ROBOT_LAYOUT: a Robot definition with a TCP tool is required");

        string? reference = nodes.TryGetValue("Workpiece", out var workpiece) && workpiece.Kind == "workpiece"
            ? workpiece.Id : null;
        if (axes == null)
        {
            var roots = new HashSet<string>(StringComparer.Ordinal);
            AddChain(tcp);
            if (reference != null) AddChain(workpiece!);
            var prescribed = waypoints.Where(waypoint => waypoint?.FixedPositions != null)
                .SelectMany(waypoint => waypoint.FixedPositions!.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
            axes = tree.Nodes.Where(node => roots.Contains(node.Id) && KinematicRobotLayout.CanSolve(node) &&
                !tree.Equipment.IsInactive(node.Id) && !prescribed.Contains(node.Address!))
                .Select(node => node.Address!).ToArray();
            if (axes.Length > 32)
                throw new McpException("KINEMATIC_ROBOT_LAYOUT: specify up to 32 adjustable axes");

            void AddChain(KinematicNode start)
            {
                for (KinematicNode? node = start; node != null; node = node.Parent is { } parent ? nodes[parent] : null)
                    if (node.IsMotion) roots.Add(node.Drive?.RootId ?? node.Id);
            }
        }

        var result = KinematicSolvePath.Run(tree, tcp.Id, axes, waypoints, reference, null, positions,
            positionToleranceMm, angleToleranceDeg, maxLinearStepMm, maxRotaryStepDeg,
            maxSubdivisionDepth, maxIterations, cancellationToken);
        return JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
    }
}
