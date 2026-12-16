using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "solve_palletizing_wrist_position", ReadOnly = true, Idempotent = true),
     Description("Подобрать внутренние углы J1–J3 по позиции центра J4 для плоского Palletizing. " +
        "Проверяет четыре геометрические ветви прямой кинематикой.")]
    public static string SolvePalletizingWristPosition(
        [Description("Полный ответ generate_robot_layout с robotInput.model=Palletizing.")] JsonElement layout,
        [Description("Мировое положение центра J4 в миллиметрах.")] double[] targetPoint,
        bool? baseFlip = null, bool? elbowUp = null, double positionToleranceMm = 0.001) =>
        JsonSerializer.Serialize(KinematicPalletizingPosition.Solve(layout, targetPoint, baseFlip, elbowUp,
            positionToleranceMm), JsonSerializerOptions.Web);
}

internal static class KinematicPalletizingPosition
{
    private const double Degrees = 180 / Math.PI;
    private const double DirectionTolerance = 1e-8;

    private sealed record Branch(bool BaseFlip, bool ElbowUp, Dictionary<string, double> Positions,
        double PositionErrorMm, double DistanceFromHomeDegrees);

    internal static object Solve(JsonElement layout, double[] targetPoint, bool? baseFlip, bool? elbowUp,
        double tolerance)
    {
        if (targetPoint is not { Length: 3 } || targetPoint.Any(value => !float.IsFinite((float)value)) ||
            !double.IsFinite(tolerance) || tolerance <= 0)
            throw Error("expected a finite target point and positive position tolerance");
        if (layout.ValueKind != JsonValueKind.Object || !layout.TryGetProperty("robotInput", out var input) ||
            input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("model", out var model) ||
            model.ValueKind != JsonValueKind.String || model.GetString() != "Palletizing" ||
            !layout.TryGetProperty("draftArguments", out var draft) || draft.ValueKind != JsonValueKind.Object ||
            !draft.TryGetProperty("definition", out var definition))
            throw Error("expected a Palletizing layout");
        var tree = KinematicTree.ForPreview(definition);
        var joints = tree.Nodes.Where(node => node.IsMotion).ToArray();
        if (tree.Group != "Robot" || joints.Length != 4 ||
            joints.Where((node, i) => node.Id != "Joint" + (i + 1) ||
                node.Parent != (i == 0 ? "RobotBase" : "Joint" + i) || node.Kind != "rotary" ||
                node.Drive != null || !KinematicRobotLayout.CanSolve(node) || tree.Equipment.IsInactive(node.Id)).Any())
            throw Error("expected a single chain of four independent rotary joints");

        var design = new Dictionary<string, double[]>(StringComparer.Ordinal);
        foreach (var node in tree.Nodes)
        {
            var local = KinematicPoses.JointMatrix(node, 0, tree.NativeSwiss);
            design[node.Id] = node.Parent == null ? local : KinematicPoses.Multiply(design[node.Parent], local);
        }

        double[][] centers = joints.Select(node => Point(design[node.Id])).ToArray();
        var axis1 = Axis(0);
        var axis2 = Axis(1);
        var axis3 = Axis(2);
        var axis4 = Axis(3);
        if (Math.Abs(Dot(axis1, axis2)) > DirectionTolerance ||
            Math.Abs(Math.Abs(Dot(axis2, axis3)) - 1) > DirectionTolerance ||
            Math.Abs(Math.Abs(Dot(axis1, axis4)) - 1) > DirectionTolerance)
            throw Error("J2 and J3 must be parallel, transverse to J1 and J4 in the design pose");

        var first = Difference(centers[2], centers[1]);
        var second = Difference(centers[3], centers[2]);
        var shoulder = Difference(centers[1], centers[0]);
        var wrist = Difference(centers[3], centers[0]);
        double l1 = Length(first), l2 = Length(second);
        double geometryTolerance = Math.Max(1, Math.Max(l1, Math.Max(l2, Length(shoulder)))) * 1e-8;
        if (l1 <= geometryTolerance || l2 <= geometryTolerance ||
            new[] { first, second, shoulder }.Any(offset => Math.Abs(Dot(offset, axis2)) > geometryTolerance))
            throw Error("the joint centers must lie in the same radial plane with two nonzero arm links");
        var radial = Difference(wrist, Multiply(axis1, Dot(wrist, axis1)));
        double radialLength = Length(radial);
        if (radialLength <= geometryTolerance)
            throw Error("the design wrist center must identify the forward side of J1");
        radial = Multiply(radial, 1 / radialLength);
        var planeNormal = Cross(radial, axis1);

        var destination = Difference(targetPoint, centers[0]);
        double height = Dot(destination, axis1);
        var horizontal = Difference(destination, Multiply(axis1, height));
        double radius = Length(horizontal);
        if (radius <= geometryTolerance)
            return Result("base_singularity", []);
        double azimuth = Math.Atan2(Dot(horizontal, Cross(axis1, radial)), Dot(horizontal, radial));
        double restShoulder = PlanarAngle(first);
        double restElbow = PlanarAngle(second) - restShoulder;
        var branches = new List<Branch>();
        bool elbowSingularity = false;
        foreach (bool flipped in new[] { false, true })
        {
            if (baseFlip.HasValue && baseFlip != flipped) continue;
            double x = (flipped ? -radius : radius) - Dot(shoulder, radial);
            double y = height - Dot(shoulder, axis1);
            double cosElbow = (x * x + y * y - l1 * l1 - l2 * l2) / (2 * l1 * l2);
            if (Math.Abs(cosElbow) > 1 + 1e-12) continue;
            if (Math.Abs(cosElbow) >= 1 - 1e-12)
            {
                elbowSingularity = true;
                continue;
            }

            foreach (bool up in new[] { false, true })
            {
                if (elbowUp.HasValue && elbowUp != up) continue;
                double elbow = (up ? 1 : -1) * Math.Acos(cosElbow);
                double pitch = Math.Atan2(y, x) - Math.Atan2(l2 * Math.Sin(elbow), l1 + l2 * cosElbow);
                double[] angles = [azimuth + (flipped ? Math.PI : 0),
                    (pitch - restShoulder) * Math.Sign(Dot(axis2, planeNormal)),
                    (elbow - restElbow) * Math.Sign(Dot(axis3, planeNormal))];
                var commands = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < angles.Length; i++)
                {
                    if (PeriodicCommand(joints[i], angles[i]) is not double command) break;
                    commands.Add(joints[i].Address!, command);
                }
                if (commands.Count != angles.Length) continue;

                var pose = KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(commands))
                    .Single(p => p.Node.Id == joints[3].Id);
                double error = Length(Difference(Point(pose.World), targetPoint));
                if (error <= tolerance)
                {
                    double distance = Length(joints.Take(3).Select(node =>
                        (commands[node.Address!] - node.Home) * node.Scale).ToArray());
                    branches.Add(new(flipped, up, commands, error, distance));
                }
            }
        }
        return Result(branches.Count > 0 ? "verified" : elbowSingularity ? "elbow_singularity" : "no_verified_branch",
            branches.OrderBy(branch => branch.DistanceFromHomeDegrees).ToArray());

        object Result(string status, Branch[] candidates) => new
        {
            schema = "mm.palletizing-wrist-position/1", status, targetPoint, wristNodeId = joints[3].Id,
            branches = candidates, selected = candidates.FirstOrDefault()
        };
        double PlanarAngle(double[] point) => Math.Atan2(Dot(point, axis1), Dot(point, radial));
        double[] Axis(int i)
        {
            var m = design[joints[i].Id];
            var d = joints[i].Direction;
            return Enumerable.Range(0, 3).Select(j =>
                m[4 * j] * d[0] + m[4 * j + 1] * d[1] + m[4 * j + 2] * d[2]).ToArray();
        }
    }

    private static double? PeriodicCommand(KinematicNode joint, double radians)
    {
        double baseCommand = joint.Design + Math.IEEERemainder(radians * Degrees, 360) / joint.Scale;
        double period = 360 / Math.Abs(joint.Scale);
        double min = Math.Ceiling((joint.Min - baseCommand) / period);
        double max = Math.Floor((joint.Max - baseCommand) / period);
        if (min > max) return null;
        double turn = Math.Clamp(Math.Round((joint.Home - baseCommand) / period), min, max);
        return baseCommand + period * turn;
    }

    private static double[] Point(double[] m) => [m[3], m[7], m[11]];
    private static double[] Difference(double[] a, double[] b) => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
    private static double[] Multiply(double[] a, double weight) => [a[0] * weight, a[1] * weight, a[2] * weight];
    private static double[] Cross(double[] a, double[] b) =>
        [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
    private static double Length(double[] a) => Math.Sqrt(Dot(a, a));
    private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
    private static McpException Error(string reason) => new("PALLETIZING_WRIST_POSITION: " + reason);
}
