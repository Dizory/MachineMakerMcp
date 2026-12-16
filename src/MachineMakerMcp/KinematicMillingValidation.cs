using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "validate_milling_kinematics", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Проверить рабочие XYZ и рамы держателей явной фрезерной схемы в опорной позе.")]
    public static string ValidateMillingKinematics(
        [Description("Явное definition группы Milling с nodes.")] JsonElement definition,
        [Description("ID инструментального держателя.")] string toolNode,
        [Description("ID держателя заготовки.")] string workpieceNode,
        [Description("Адреса в порядке рабочих X, Y, Z. По умолчанию X, Y, Z.")] string[]? addresses = null,
        [Description("Координаты осей в опорной позе. Пропущенные значения берутся из home.")] JsonElement? positions = null) =>
        JsonSerializer.Serialize(KinematicMillingValidation.Check(definition, toolNode, workpieceNode, addresses, positions),
            JsonSerializerOptions.Web);
}

internal static class KinematicMillingValidation
{
    private const double Tolerance = 1e-6;
    private static readonly int[] RotationEntries = [0, 1, 2, 4, 5, 6, 8, 9, 10];
    private sealed record Diagnostic(string Status, string Code, string Subject, object? Facts = null);

    internal static object Check(JsonElement definition, string toolId, string workpieceId, string[]? addresses,
        JsonElement? positions)
    {
        addresses ??= ["X", "Y", "Z"];
        if (addresses.Length != 3 || addresses.Any(string.IsNullOrWhiteSpace) ||
            addresses.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 3)
            throw new McpException("MILLING_VALIDATION: provide three distinct addresses in X, Y, Z order");
        var tree = KinematicTree.Parse(definition, diagnoseMillingScale: true);
        if (tree.Group != "Milling")
            throw new McpException("MILLING_VALIDATION: requires group Milling");

        var poses = KinematicPoses.Solve(tree, positions)
            .Where(item => !tree.Equipment.IsInactive(item.Node.Id))
            .ToDictionary(item => item.Node.Id, StringComparer.Ordinal);
        var issues = new List<Diagnostic>();
        var tool = Holder(toolId, "tool");
        var workpiece = Holder(workpieceId, "workpiece");
        var root = poses.Values.Single(item => item.Node.Kind == "base");
        var directions = new List<double[]>();
        for (int i = 0; i < addresses.Length; i++)
        {
            string address = addresses[i];
            var pose = poses.Values.SingleOrDefault(item =>
                string.Equals(item.Node.Address, address, StringComparison.OrdinalIgnoreCase));
            if (pose == null)
            {
                issues.Add(new("uncheckable", "AXIS_UNAVAILABLE", address));
                continue;
            }

            var node = pose.Node;
            if (node.Kind != "linear")
            {
                issues.Add(new("mismatch", "AXIS_NOT_LINEAR", address, new { node.Id, node.Kind }));
                continue;
            }

            if (Math.Abs(Math.Abs(node.Scale) - 1) > Tolerance)
                issues.Add(new("mismatch", "AXIS_SCALE", address, new { node.Id, node.Scale }));
            if (tool == null || workpiece == null) continue;
            bool movesTool = OnBranch(tool, pose);
            bool movesWorkpiece = OnBranch(workpiece, pose);
            if (movesTool == movesWorkpiece || tree.Nodes.Any(other => !tree.Equipment.IsInactive(other.Id) &&
                other.Drive?.RootId == node.Id))
            {
                issues.Add(new("uncheckable", "AXIS_RELATIVE_MOTION_UNSUPPORTED", address, new { movesTool, movesWorkpiece }));
                continue;
            }

            var parent = poses[node.Parent!];
            var world = Rotate(parent.World, node.Direction);
            double sign = Math.Sign(node.Scale) * (movesTool ? 1 : -1);
            double[] relative = [sign * DotColumn(root.World, 0, world), sign * DotColumn(root.World, 1, world),
                sign * DotColumn(root.World, 2, world)];
            directions.Add(relative);
            var expected = new double[3];
            expected[i] = 1;
            if (relative.Where((value, j) => Math.Abs(value - expected[j]) > Tolerance).Any())
                issues.Add(new("mismatch", "AXIS_RELATIVE_DIRECTION", address, new { expected, actual = relative, movesTool, movesWorkpiece }));
        }

        if (directions.Count == 3)
        {
            var a = directions[0];
            var b = directions[1];
            var c = directions[2];
            double determinant = a[0] * (b[1] * c[2] - b[2] * c[1]) -
                a[1] * (b[0] * c[2] - b[2] * c[0]) + a[2] * (b[0] * c[1] - b[1] * c[0]);
            if (Math.Abs(determinant - 1) > Tolerance)
                issues.Add(new("mismatch", "AXIS_BASIS", "XYZ", new { determinant }));
        }
        else
            issues.Add(new("uncheckable", "AXIS_BASIS_INCOMPLETE", "XYZ"));

        if (tool != null) CompareOrientation(tool, root, "TOOL_BASE_ORIENTATION");
        if (tool != null && workpiece != null) CompareOrientation(workpiece, tool, "HOLDER_ORIENTATION");

        return new
        {
            schema = "mm.milling-kinematics-validation/1", tree.Name, addresses, toolNode = toolId, workpieceNode = workpieceId,
            status = issues.Any(issue => issue.Status == "mismatch") ? "mismatch" : issues.Count == 0 ? "pass" : "uncheckable",
            issues
        };

        KinematicPoses.Pose? Holder(string id, string kind)
        {
            if (poses.TryGetValue(id, out var item) && item.Node.Kind == kind) return item;
            issues.Add(new("uncheckable", "HOLDER_UNAVAILABLE", id, new { expectedKind = kind, actualKind = item?.Node.Kind }));
            return null;
        }

        void CompareOrientation(KinematicPoses.Pose actual, KinematicPoses.Pose expected, string code)
        {
            double difference = RotationEntries.Max(i => Math.Abs(actual.World[i] - expected.World[i]));
            if (difference > Tolerance)
                issues.Add(new("mismatch", code, actual.Node.Id, new { reference = expected.Node.Id, maxMatrixDifference = difference }));
        }
    }

    private static bool OnBranch(KinematicPoses.Pose holder, KinematicPoses.Pose axis) =>
        holder.Path.StartsWith(axis.Path + "/", StringComparison.Ordinal);

    private static double[] Rotate(double[] matrix, double[] vector) =>
    [
        matrix[0] * vector[0] + matrix[1] * vector[1] + matrix[2] * vector[2],
        matrix[4] * vector[0] + matrix[5] * vector[1] + matrix[6] * vector[2],
        matrix[8] * vector[0] + matrix[9] * vector[1] + matrix[10] * vector[2]
    ];

    private static double DotColumn(double[] matrix, int column, double[] vector) =>
        matrix[column] * vector[0] + matrix[column + 4] * vector[1] + matrix[column + 8] * vector[2];
}
