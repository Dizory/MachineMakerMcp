using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "solve_spherical_wrist_robot_pose", ReadOnly = true, Idempotent = true),
     Description("Проверить геометрические ветви стандартного Robot6Axes с плоской рукой и сферическим запястьем.")]
    public static string SolveSphericalWristRobotPose(
        [Description("Полный результат generate_robot_layout с robotInput.model=Robot6Axes.")] JsonElement layout,
        [Description("Целевая матрица TCP в мировой системе, 4x4 по строкам.")] double[] targetFrame,
        bool? baseFlip = null, bool? elbowUp = null, bool? wristFlip = null,
        double positionToleranceMm = 0.001, double angleToleranceDeg = 0.01) =>
        JsonSerializer.Serialize(KinematicSphericalWrist.Solve(layout, targetFrame, baseFlip, elbowUp, wristFlip,
            positionToleranceMm, angleToleranceDeg), JsonSerializerOptions.Web);
}

internal static class KinematicSphericalWrist
{
    private const double GeometryEpsilon = 1e-8;
    private const double Degrees = 180 / Math.PI;
    private sealed record Branch(bool BaseFlip, bool ElbowUp, bool WristFlip, Dictionary<string, double> Positions,
        double PositionErrorMm, double AngleErrorDeg, double DistanceFromHomeDegrees);

    internal static object Solve(JsonElement layout, double[] target, bool? baseFlip, bool? elbowUp, bool? wristFlip,
        double positionTolerance, double angleTolerance)
    {
        if (target is not { Length: 16 } || target.Any(value => !float.IsFinite((float)value)) ||
            !AssemblyTools.IsRigid(target, 1e-8) ||
            !double.IsFinite(positionTolerance) || positionTolerance <= 0 ||
            !double.IsFinite(angleTolerance) || angleTolerance is <= 0 or > 180)
            throw Error("expected a rigid target frame and positive tolerances");

        if (layout.ValueKind != JsonValueKind.Object || !layout.TryGetProperty("robotInput", out var input) ||
            input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("model", out var model) ||
            model.ValueKind != JsonValueKind.String || model.GetString() != "Robot6Axes" ||
            !layout.TryGetProperty("draftArguments", out var draft) || draft.ValueKind != JsonValueKind.Object ||
            !draft.TryGetProperty("definition", out var definition))
            throw Profile("expected an explicit Robot6Axes layout");

        var tree = KinematicTree.ForPreview(definition);
        var joints = tree.Nodes.Where(node => node.IsMotion).ToArray();
        if (tree.Group != "Robot" || joints.Length != 6 ||
            joints.Where((node, i) => node.Id != "Joint" + (i + 1) ||
                node.Parent != (i == 0 ? "RobotBase" : "Joint" + i) || node.Kind != "rotary" ||
                node.Drive != null || !KinematicRobotLayout.CanSolve(node) || tree.Equipment.IsInactive(node.Id)).Any() ||
            tree.Nodes.SingleOrDefault(node => node.Id == "TCP") is not { Kind: "tool", Parent: "Flange" } ||
            tree.Nodes.SingleOrDefault(node => node.Id == "Flange") is not { Kind: "fixed", Parent: "Joint6" })
            throw Profile("expected six independent joint rotations with a fixed TCP on the flange");

        var design = new Dictionary<string, double[]>(StringComparer.Ordinal);
        foreach (var node in tree.Nodes)
        {
            var local = KinematicPoses.JointMatrix(node, 0, tree.NativeSwiss);
            design[node.Id] = node.Parent == null ? local : KinematicPoses.Multiply(design[node.Parent], local);
        }

        double[][] centers = joints.Select(node => Point(design[node.Id])).ToArray();
        double[][] axes = joints.Select(node => Rotate(design[node.Id], node.Direction)).ToArray();
        var axial = axes[0];
        var shoulder = Difference(centers[1], centers[0]);
        var upper = Difference(centers[2], centers[1]);
        var forearm = Difference(centers[3], centers[2]);
        double first = Length(upper), second = Length(forearm);
        double geometryTolerance = GeometryEpsilon * Math.Max(1, Math.Max(first, Math.Max(second, Length(shoulder))));
        if (first <= geometryTolerance || second <= geometryTolerance ||
            Math.Abs(Dot(axial, axes[1])) > GeometryEpsilon || !Parallel(axes[1], axes[2]) ||
            new[] { shoulder, upper, forearm }.Any(delta => Math.Abs(Dot(delta, axes[1])) > geometryTolerance))
            throw Profile("J1–J3 must form a nondegenerate radial planar arm");
        if (Length(Difference(centers[3], centers[4])) > geometryTolerance ||
            Length(Difference(centers[3], centers[5])) > geometryTolerance ||
            Math.Abs(Dot(axes[3], axes[4])) > GeometryEpsilon || !Parallel(axes[3], axes[5]))
            throw Profile("J4–J6 must share one origin, with orthogonal J4/J5 and parallel J4/J6 at design");

        var restWrist = Difference(centers[3], centers[0]);
        var radial = Difference(restWrist, Scale(axial, Dot(restWrist, axial)));
        double reach = Length(radial);
        if (reach <= geometryTolerance) throw Profile("design wrist must identify the forward side of J1");
        radial = Scale(radial, 1 / reach);
        var pitchAxis = Cross(radial, axial);
        double restShoulder = Pitch(upper);
        double restElbow = Pitch(forearm) - restShoulder;

        var toolDesign = design["TCP"];
        var toolOffset = Rotate(Transpose(toolDesign), Difference(Point(toolDesign), centers[3]));
        var wrist = Difference(Point(target), Rotate(target, toolOffset));
        var wristRelative = Difference(wrist, centers[0]);
        double height = Dot(wristRelative, axial);
        var horizontal = Difference(wristRelative, Scale(axial, height));
        double radius = Length(horizontal);
        var singularities = new HashSet<string>();
        var candidates = new List<Branch>();
        bool insideArmReach = false;
        if (radius <= geometryTolerance)
        {
            singularities.Add("base");
            return Result();
        }

        double azimuth = Math.Atan2(Dot(horizontal, Cross(axial, radial)), Dot(horizontal, radial));
        var joint4DesignOrientation = design[joints[3].Id];
        var wristToTool = KinematicPoses.Multiply(Transpose(joint4DesignOrientation), toolDesign);
        var wristX = Cross(joints[4].Direction, joints[3].Direction);
        var wristY = joints[4].Direction;
        var wristZ = joints[3].Direction;
        double wristEndSign = Math.Sign(Dot(joints[3].Direction, joints[5].Direction));
        foreach (bool flipped in Choices(baseFlip))
        {
            double x = (flipped ? -radius : radius) - Dot(shoulder, radial);
            double y = height - Dot(shoulder, axial);
            double cosine = (x * x + y * y - first * first - second * second) / (2 * first * second);
            if (Math.Abs(cosine) > 1 + 1e-12) continue;
            insideArmReach = true;
            if (Math.Abs(cosine) >= 1 - 1e-12)
            {
                singularities.Add("elbow");
                continue;
            }
            foreach (bool up in Choices(elbowUp))
            {
                double elbow = (up ? 1 : -1) * Math.Acos(cosine);
                double pitch = Math.Atan2(y, x) - Math.Atan2(second * Math.Sin(elbow), first + second * cosine);
                double[] arm = [azimuth + (flipped ? Math.PI : 0),
                    (pitch - restShoulder) * Math.Sign(Dot(axes[1], pitchAxis)),
                    (elbow - restElbow) * Math.Sign(Dot(axes[2], pitchAxis))];
                var commands = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                if (!SetCommands(commands, arm, 0)) continue;
                var wristPose = KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(commands))
                    .Single(pose => pose.Node.Id == "Joint4").World;
                // Remove the home J4 rotation from the frame before resolving the spherical wrist.
                var inverseHome = KinematicPoses.JointMatrix(joints[3], -joints[3].Displacement(joints[3].Home), false);
                var wristRest = KinematicPoses.Multiply(wristPose, inverseHome);
                var wristRotation = KinematicPoses.Multiply(KinematicPoses.Multiply(Transpose(wristRest), target), Transpose(wristToTool));
                double zx = Entry(wristZ, wristX);
                double zy = Entry(wristZ, wristY);
                double zz = Entry(wristZ, wristZ);
                double sine = double.Hypot(zx, zy);
                if (sine <= GeometryEpsilon)
                {
                    singularities.Add("wrist");
                    continue;
                }
                double middle = Math.Atan2(sine, zz);
                double start = Math.Atan2(Entry(wristY, wristZ), Entry(wristX, wristZ));
                double end = Math.Atan2(zy, -zx);
                foreach (bool alternate in Choices(wristFlip))
                {
                    double turn = alternate ? Math.PI : 0;
                    double[] wristAngles = [start + turn, alternate ? -middle : middle, (end + turn) * wristEndSign];
                    if (!SetCommands(commands, wristAngles, 3)) continue;
                    var actual = KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(commands))
                        .Single(pose => pose.Node.Id == "TCP").World;
                    double positionError = Length(Difference(Point(actual), Point(target)));
                    var difference = KinematicPoses.Multiply(Transpose(actual), target);
                    double sinError = 0.5 * Length([difference[9] - difference[6], difference[2] - difference[8], difference[4] - difference[1]]);
                    double cosError = 0.5 * (difference[0] + difference[5] + difference[10] - 1);
                    double angleError = Math.Atan2(sinError, cosError) * Degrees;
                    if (positionError <= positionTolerance && angleError <= angleTolerance)
                    {
                        double distance = Length(joints.Select(node =>
                            (commands[node.Address!] - node.Home) * node.Scale).ToArray());
                        candidates.Add(new(flipped, up, alternate, new(commands, commands.Comparer), positionError, angleError, distance));
                    }
                }
                double Entry(double[] row, double[] col) => Dot(row, Rotate(wristRotation, col));
            }
        }
        return Result();

        double Pitch(double[] vector) => Math.Atan2(Dot(vector, axial), Dot(vector, radial));
        bool SetCommands(Dictionary<string, double> commands, double[] radians, int offset)
        {
            for (int i = 0; i < radians.Length; i++)
            {
                var joint = joints[i + offset];
                double value = joint.Design + Math.IEEERemainder(radians[i] * Degrees, 360) / joint.Scale;
                double period = 360 / Math.Abs(joint.Scale);
                double min = Math.Ceiling((joint.Min - value) / period);
                double max = Math.Floor((joint.Max - value) / period);
                if (min > max) return false;
                double turn = Math.Clamp(Math.Round((joint.Home - value) / period), min, max);
                commands[joint.Address!] = value + turn * period;
            }
            return true;
        }

        object Result()
        {
            var branches = candidates.OrderBy(branch => branch.DistanceFromHomeDegrees).ToArray();
            string status = branches.Length > 0 ? "verified" : singularities.Count > 0 ? "singular" :
                insideArmReach ? "no_verified_branch" : "unreachable";
            return new
            {
                schema = "mm.spherical-wrist-robot-pose/1", status, singularities,
                wristCenterMm = wrist, branches, selected = branches.FirstOrDefault()
            };
        }
    }

    private static bool[] Choices(bool? choice) => choice is bool fixedValue ? [fixedValue] : [false, true];
    private static bool Parallel(double[] a, double[] b) => Math.Abs(Math.Abs(Dot(a, b)) - 1) <= GeometryEpsilon;
    private static double[] Point(double[] m) => [m[3], m[7], m[11]];
    private static double[] Transpose(double[] m) => [m[0], m[4], m[8], 0, m[1], m[5], m[9], 0, m[2], m[6], m[10], 0, 0, 0, 0, 1];
    private static double[] Rotate(double[] m, double[] a) =>
        [m[0] * a[0] + m[1] * a[1] + m[2] * a[2], m[4] * a[0] + m[5] * a[1] + m[6] * a[2], m[8] * a[0] + m[9] * a[1] + m[10] * a[2]];
    private static double[] Scale(double[] a, double multiplier) => a.Select(value => value * multiplier).ToArray();
    private static double[] Difference(double[] a, double[] b) => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
    private static double[] Cross(double[] a, double[] b) =>
        [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
    private static double Dot(double[] a, double[] b) => a.Zip(b, (x, y) => x * y).Sum();
    private static double Length(double[] a) => Math.Sqrt(a.Sum(value => value * value));
    private static McpException Profile(string reason) => Error("outside_profile: " + reason);
    private static McpException Error(string reason) => new("SPHERICAL_WRIST_ROBOT: " + reason);
}
