using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class RobotConfigurationTools
{
    public sealed record JointWindow(double Min, double Max);

    [McpServerTool(Name = "solve_robot_configuration", ReadOnly = true, Idempotent = true),
     Description("Численно подобрать позу последовательного робота по именованным конфигурациям и проверить её прямой кинематикой.")]
    public static string SolveRobotConfiguration(
        JsonElement definition, string mechanism, string nodeId, string[] axes,
        double[] targetFrame, Dictionary<string, Dictionary<string, double>> configurations,
        string selection = "proximitySearch", string? preferredConfiguration = null,
        JsonElement? referencePositions = null, string? referenceNodeId = null,
        double positionToleranceMm = 0.001, double angleToleranceDeg = 0.01,
        int maxIterations = 100, Dictionary<string, Dictionary<string, JointWindow>>? configurationWindows = null,
        CancellationToken cancellationToken = default)
    {
        if (targetFrame is not { Length: 16 } || targetFrame.Any(v => !double.IsFinite(v)) ||
            !AssemblyTools.IsRigid(targetFrame))
            throw new McpException("Expected a rigid row-major 4x4 target.");
        if (configurations is not { Count: >= 1 and <= 16 } ||
            configurations.Any(c => string.IsNullOrWhiteSpace(c.Key) || c.Value == null) ||
            selection is not ("explicit" or "geometricHint" or "proximitySearch") ||
            (selection != "proximitySearch" && preferredConfiguration == null) ||
            (preferredConfiguration != null && !configurations.ContainsKey(preferredConfiguration)))
            throw new McpException("Expected named seeds and a valid configuration selection.");
        var tree = KinematicTree.ForPreview(definition);
        var independent = tree.Nodes.Where(n => n.Address != null && n.Drive == null)
            .ToDictionary(n => n.Address!, StringComparer.OrdinalIgnoreCase);
        var all = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var axis in independent) all.Add(axis.Key, axis.Value.Home);
        foreach (var position in KinematicPoses.ReadPositions(referencePositions, independent))
            all[position.Key] = position.Value;

        int expectedCount = mechanism switch
        {
            "Scara4Axes" or "ScaraColumn4Axes" or "Robot4Axes" or "Palletizing" => 4,
            "Robot5Axes" => 5,
            "Robot6Axes" or "OffsetWrist6Axes" or "NearSphericalWrist6Axes" or "Robot6AxesHeavyDuty"
                or "Robot6AxesFlexibleHeavyDuty" or "Cobot6Axes" => 6,
            "Cobot7Axes" => 7,
            _ => throw new McpException("Unknown serial robot mechanism.")
        };
        if (tree.Group != "Robot" || axes == null || axes.Length != expectedCount ||
            axes.Distinct(StringComparer.OrdinalIgnoreCase).Count() != axes.Length ||
            axes.Any(a => a == null || !independent.ContainsKey(a)))
            throw new McpException("Expected independent robot axes in kinematic order.");
        var joints = axes.Select(a => independent[a]).ToArray();
        var nodes = tree.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        string jointKinds = string.Concat(joints.Select(n => n.Kind switch
        {
            "rotary" => "R",
            "linear" => "P",
            _ => "?"
        }));
        string expectedKinds = mechanism switch
        {
            "Scara4Axes" => "RRPR",
            "ScaraColumn4Axes" => "PRRR",
            _ => new string('R', expectedCount)
        };
        if (jointKinds != expectedKinds || !IsBelow(nodeId, joints[^1].Id) ||
            joints.Skip(1).Where((joint, i) => !IsBelow(joint.Id, joints[i].Id)).Any())
            throw new McpException($"Expected a {expectedKinds} robot chain leading to the target node.");

        var windows = new Dictionary<string, Dictionary<string, JointWindow>>(StringComparer.Ordinal);
        if (configurationWindows != null)
        {
            foreach (var (name, restrictions) in configurationWindows)
            {
                if (!configurations.ContainsKey(name) || restrictions == null)
                    throw new McpException("Joint windows must belong to a named configuration.");
                var limits = new Dictionary<string, JointWindow>(StringComparer.OrdinalIgnoreCase);
                foreach (var (address, window) in restrictions)
                {
                    if (!axes.Contains(address, limits.Comparer) || window == null ||
                        !double.IsFinite(window.Min) || !double.IsFinite(window.Max) || window.Min > window.Max ||
                        window.Min < independent[address].Min || window.Max > independent[address].Max ||
                        !limits.TryAdd(address, window))
                        throw new McpException($"Invalid configuration window for '{address}'.");
                }
                windows.Add(name, limits);
            }
        }

        var rotation = KinematicRobotBaseCalibration.FixedXyzAngles(targetFrame);
        double[] point = [targetFrame[3], targetFrame[7], targetFrame[11]];
        var candidates = new List<ConfigurationResult>();
        foreach (var (name, seed) in configurations.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            if (selection == "explicit" && name != preferredConfiguration) continue;
            cancellationToken.ThrowIfCancellationRequested();
            var start = new Dictionary<string, double>(all, all.Comparer);
            var positions = KinematicPoses.ReadPositions(JsonSerializer.SerializeToElement(seed), independent);
            foreach (var (address, value) in positions) start[address] = value;
            var result = KinematicSolve.Run(tree, nodeId, axes, point, rotation, referenceNodeId, null,
                JsonSerializer.SerializeToElement(start), positionToleranceMm, angleToleranceDeg, maxIterations, cancellationToken);
            double distance = joints.Sum(axis =>
            {
                double travel = axis.Max - axis.Min;
                return Math.Pow((result.Positions[axis.Address!] - all[axis.Address!]) / travel, 2);
            });
            bool withinConfiguration = !windows.TryGetValue(name, out var limits) ||
                limits.All(limit => result.Positions[limit.Key] >= limit.Value.Min &&
                    result.Positions[limit.Key] <= limit.Value.Max);
            candidates.Add(new(name, distance, withinConfiguration, result));
        }

        var selected = candidates.Where(c => c.WithinConfiguration && c.Solution.Status == "converged")
            .OrderBy(c => selection == "geometricHint" && c.Configuration == preferredConfiguration ? 0 : 1)
            .ThenBy(c => c.NormalizedDistanceSquared).FirstOrDefault();
        return JsonSerializer.Serialize(new
        {
            schema = "mm.robot-configuration/1", mechanism, selection, selected, candidates
        }, JsonSerializerOptions.Web);

        bool IsBelow(string nodeId, string ancestor)
        {
            while (nodes.TryGetValue(nodeId, out var node) && node.Parent != null)
            {
                if (node.Parent == ancestor) return true;
                nodeId = node.Parent;
            }
            return false;
        }
    }

    private sealed record ConfigurationResult(string Configuration, double NormalizedDistanceSquared, bool WithinConfiguration,
        KinematicSolve.Result Solution);
}
