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
        int maxSubdivisionDepth = 6, int maxIterations = 100, CancellationToken cancellationToken = default,
        [Description("До 16 начальных поз по адресам осей для поиска доступных ветвей.")]
        Dictionary<string, double>[]? branchSeeds = null,
        [Description("Индекс начальной позы для явного выбора ветви, начиная с нуля.")]
        int? branchIndex = null,
        [Description("Число автоматических начальных поз, включая исходную (0–16).")]
        int automaticBranchCount = 0,
        [Description("Имена заданных branchSeeds в том же порядке.")]
        string[]? branchNames = null,
        [Description("Имя начальной позы из branchNames для явного выбора.")]
        string? branchName = null)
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

        object Run(JsonElement? seed) => KinematicSolvePath.Run(tree, tcp.Id, axes, waypoints, reference, null, seed,
            positionToleranceMm, angleToleranceDeg, maxLinearStepMm, maxRotaryStepDeg,
            maxSubdivisionDepth, maxIterations, cancellationToken);

        if (automaticBranchCount is < 0 or > 16 || automaticBranchCount > 0 && branchSeeds != null)
            throw new McpException("KINEMATIC_ROBOT_LAYOUT: automatic poses require a count from 1 to 16 and no explicit seeds");
        if (branchSeeds == null && branchIndex == null && automaticBranchCount == 0 && branchNames == null && branchName == null)
            return JsonSerializer.Serialize(Run(positions), JsonSerializerOptions.Web);

        var independent = tree.Nodes.Where(node => node.Address != null && node.Drive == null)
            .ToDictionary(node => node.Address!, StringComparer.OrdinalIgnoreCase);
        var common = KinematicPoses.ReadPositions(positions, independent);
        if (automaticBranchCount > 0)
            branchSeeds = AutomaticSeeds(independent, axes, common, automaticBranchCount);
        if (branchSeeds is not { Length: >= 1 and <= 16 } || branchSeeds.Any(seed => seed == null) ||
            branchIndex is < 0 || branchIndex >= branchSeeds.Length ||
            branchNames != null && (branchNames.Length != branchSeeds.Length ||
                branchNames.Any(string.IsNullOrWhiteSpace) || branchNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != branchNames.Length))
            throw new McpException("KINEMATIC_ROBOT_LAYOUT: invalid branch seeds, names or index");

        if (branchName != null)
        {
            if (branchIndex != null || branchNames == null)
                throw new McpException("KINEMATIC_ROBOT_LAYOUT: branchName requires branchNames and no branchIndex");
            int index = Array.FindIndex(branchNames, name => string.Equals(name, branchName, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                throw new McpException("KINEMATIC_ROBOT_LAYOUT: selected branch name was not found");
            branchIndex = index;
        }

        var branches = new List<(int Index, JsonElement Path)>();
        foreach (int index in branchIndex is int selected ? new[] { selected } : Enumerable.Range(0, branchSeeds.Length))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var seed = new Dictionary<string, double>(common, common.Comparer);
            foreach (var (address, value) in KinematicPoses.ReadPositions(
                JsonSerializer.SerializeToElement(branchSeeds[index]), independent))
                seed[address] = value;
            branches.Add((index, JsonSerializer.SerializeToElement(Run(JsonSerializer.SerializeToElement(seed)),
                JsonSerializerOptions.Web)));
        }
        int? selectedBranch = branches.Where(branch => branch.Path.GetProperty("status").GetString() == "sampled_within_tolerances")
            .Select(branch => (int?)branch.Index).FirstOrDefault();
        return JsonSerializer.Serialize(new
        {
            schema = "mm.robot-layout-branches/1", selectedBranch,
            branches = branches.Select(branch => new { branch.Index, name = branchNames?[branch.Index], branch.Path })
        }, JsonSerializerOptions.Web);
    }

    private static Dictionary<string, double>[] AutomaticSeeds(Dictionary<string, KinematicNode> independent,
        string[] axes, Dictionary<string, double> common, int count)
    {
        int[] bases = [2, 3, 5, 7, 11, 13, 17, 19, 23, 29, 31, 37, 41, 43, 47, 53,
            59, 61, 67, 71, 73, 79, 83, 89, 97, 101, 103, 107, 109, 113, 127, 131];
        if (axes.Length > bases.Length || axes.Any(axis => axis == null || !independent.ContainsKey(axis)) ||
            axes.Distinct(StringComparer.OrdinalIgnoreCase).Count() != axes.Length)
            throw new McpException("KINEMATIC_ROBOT_LAYOUT: invalid axes for automatic poses");

        var seeds = new Dictionary<string, double>[count];
        seeds[0] = new(StringComparer.OrdinalIgnoreCase);
        for (int sample = 1; sample < count; sample++)
        {
            var seed = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            for (int axis = 0; axis < axes.Length; axis++)
            {
                var joint = independent[axes[axis]];
                if (joint.Kind != "rotary" || joint.Stations.HasValue) continue;
                double center = common.GetValueOrDefault(axes[axis], joint.Home);
                double radius = 180 / Math.Abs(joint.Scale);
                double min = Math.Max(joint.Min, center - radius);
                double max = Math.Min(joint.Max, center + radius);
                seed.Add(axes[axis], min + (max - min) * Fraction(sample, bases[axis]));
            }
            seeds[sample] = seed;
        }
        return seeds;

        static double Fraction(int index, int radix)
        {
            double value = 0;
            double place = 1d / radix;
            for (; index > 0; index /= radix, place /= radix)
                value += (index % radix) * place;
            return value;
        }
    }
}
