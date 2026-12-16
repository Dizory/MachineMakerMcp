using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public sealed record KinematicDeltaGeometry(double BaseRadiusMm, double PlatformRadiusMm,
    double UpperArmMm, double RodMm, double[] MinAnglesDeg, double[] MaxAnglesDeg,
    double[]? BaseOriginMm = null, double[]? BaseRotationDeg = null);

public static partial class OsdTools
{
    [McpServerTool(Name = "solve_delta_kinematics", ReadOnly = true, Idempotent = true),
     Description("Прямая или обратная кинематика Delta с тремя одинаковыми рычагами и параллельной платформой. " +
        "Возвращает геометрию, остатки замыкания и статическое definition для preview_machine_kinematics.")]
    public static string SolveDeltaKinematics(
        [Description("Радиусы окружностей шарниров, длины рычага и тяги, пределы каждой оси и мировая поза базы.")]
        KinematicDeltaGeometry geometry,
        [Description("Три команды в градусах для прямой задачи.")] double[]? anglesDeg = null,
        [Description("Мировой центр платформы [x,y,z] в мм для обратной задачи.")] double[]? centerMm = null,
        [Description("Ветвь прямой задачи: negative или positive по ориентированной нормали плоскости центров сфер.")]
        string? platformBranch = null,
        [Description("Ветви обратной задачи для рычагов 1–3: по одному значению minus или plus.")]
        string[]? armBranches = null,
        double toleranceMm = 0.000001,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return JsonSerializer.Serialize(KinematicDelta.Run(geometry, anglesDeg, centerMm, platformBranch,
            armBranches, toleranceMm), JsonSerializerOptions.Web);
    }

    [McpServerTool(Name = "bake_delta_kinematic_path", ReadOnly = true, Idempotent = true),
     Description("Экспорт движения Delta с тремя приводными рычагами, тягами и поступательной платформой вдоль заданной траектории. " +
        "При проверенном замыкании возвращает definition для create_kinematic_draft с одним параметром Path.")]
    public static string BakeDeltaKinematicPath(
        [Description("Геометрия Delta как в solve_delta_kinematics.")] KinematicDeltaGeometry geometry,
        [Description("2–32 опорные тройки углов верхних рычагов в градусах.")] double[][] anglesDeg,
        [Description("Ветвь платформы negative или positive, одна на всю траекторию.")] string platformBranch,
        int subdivisions = 8, double positionToleranceMm = 0.1, double xmlLinearToleranceMm = 0.01,
        double xmlRotaryToleranceDeg = 0.01, double maxRotaryStepDeg = 45, CancellationToken cancellationToken = default) =>
        KinematicDelta.Bake(geometry, anglesDeg, platformBranch, subdivisions, positionToleranceMm,
            xmlLinearToleranceMm, xmlRotaryToleranceDeg, maxRotaryStepDeg, cancellationToken);
}

internal static class KinematicDelta
{
    private readonly record struct V(double X, double Y, double Z)
    {
        internal double Norm => double.Hypot(double.Hypot(X, Y), Z);
        internal double[] Coordinates => [X, Y, Z];
        internal double Dot(V other) => X * other.X + Y * other.Y + Z * other.Z;
        internal V Cross(V other) => new(Y * other.Z - Z * other.Y, Z * other.X - X * other.Z, X * other.Y - Y * other.X);
        public static V operator +(V left, V right) => new(left.X + right.X, left.Y + right.Y, left.Z + right.Z);
        public static V operator -(V left, V right) => new(left.X - right.X, left.Y - right.Y, left.Z - right.Z);
        public static V operator *(V vector, double scale) => new(vector.X * scale, vector.Y * scale, vector.Z * scale);
        public static V operator /(V vector, double scale) => vector * (1 / scale);
    }

    private sealed record SpherePlane(V Midpoint, V Normal, double PlanarRadius);
    private sealed record MotionPose(V Center, V[] Elbows, double[] Angles, string? Branch);
    private static readonly V[] Radial = [new(1, 0, 0), new(-0.5, Math.Sqrt(3) / 2, 0), new(-0.5, -Math.Sqrt(3) / 2, 0)];

    internal static object Run(KinematicDeltaGeometry geometry, double[]? anglesDeg, double[]? centerMm,
        string? platformBranch, string[]? armBranches, double toleranceMm) =>
        Run(geometry, anglesDeg, centerMm, platformBranch, armBranches, toleranceMm, out _);

    private static object Run(KinematicDeltaGeometry geometry, double[]? anglesDeg, double[]? centerMm,
        string? platformBranch, string[]? armBranches, double toleranceMm, out MotionPose? motion)
    {
        motion = null;
        bool forward = anglesDeg != null;
        if (geometry == null || forward == (centerMm != null) || !(toleranceMm > 0) || !double.IsFinite(toleranceMm) ||
            !Triple(geometry.MinAnglesDeg) || !Triple(geometry.MaxAnglesDeg) ||
            (geometry.BaseOriginMm != null && !Triple(geometry.BaseOriginMm)) ||
            (geometry.BaseRotationDeg != null && !Triple(geometry.BaseRotationDeg)) ||
            (forward && (!Triple(anglesDeg) || platformBranch is not ("positive" or "negative") || armBranches != null)) ||
            (!forward && (!Triple(centerMm) || platformBranch != null || armBranches is not { Length: 3 } ||
                armBranches.Any(branch => branch is not ("plus" or "minus")))))
            throw new McpException("Invalid Delta geometry, target or branch selection.");

        var dimensions = new[] { geometry.BaseRadiusMm, geometry.PlatformRadiusMm, geometry.UpperArmMm, geometry.RodMm };
        if (dimensions.Any(value => value <= 0 || !double.IsFinite(value)) ||
            Enumerable.Range(0, 3).Any(i => geometry.MinAnglesDeg[i] > geometry.MaxAnglesDeg[i] ||
                geometry.MaxAnglesDeg[i] - geometry.MinAnglesDeg[i] >= 360))
            throw new McpException("Delta dimensions must be positive and each angle range must span less than 360 degrees.");

        // Scale geometric predicates to the size of the mechanism.
        double scale = dimensions.Max();
        double b = geometry.BaseRadiusMm / scale, p = geometry.PlatformRadiusMm / scale;
        double arm = geometry.UpperArmMm / scale, rod = geometry.RodMm / scale;
        double tol = toleranceMm / scale;
        const double roundoff = 1e-13;
        if (Math.Min(arm, rod) <= roundoff)
            throw new McpException("Delta link ratios are outside the numeric range.");

        V[] radial = Radial;
        V origin = ToVector(geometry.BaseOriginMm ?? [0, 0, 0]);
        var baseRotation = geometry.BaseRotationDeg ?? [0, 0, 0];
        var baseNode = new KinematicNode("DeltaBase", "Base", "fixed", [0, 0, 0], [0, 0, 0],
            null, 0, 0, 0, 0, "", 1, 0, null) { Rotation = baseRotation };
        var rotation = KinematicPoses.Orientation(baseNode);
        double[] solvedAngles = forward ? anglesDeg! : new double[3];
        V center = default;
        string? reachedBranch;

        if (!forward)
        {
            center = ToLocal(ToVector(centerMm!));
            if (!double.IsFinite(center.Norm))
                throw new McpException("Delta target exceeds the numeric range.");
            // Every platform anchor is within the combined link reach of its base anchor.
            for (int i = 0; i < 3; i++)
            {
                V q = center + radial[i] * (p - b);
                double distance = q.Norm;
                if (distance > arm + rod + roundoff || distance < Math.Abs(arm - rod) - roundoff)
                    return Failure("unreachable", "rod_and_arm_reach", i);
                double horizontal = q.Dot(radial[i]), vertical = -q.Z;
                double amplitude = double.Hypot(horizontal, vertical);
                double rhs = (distance * distance + arm * arm - rod * rod) / (2 * arm);
                if (amplitude <= roundoff)
                    return Math.Abs(rhs) <= roundoff
                        ? Failure("singular", "arm_angle_underdetermined", i)
                        : Failure("unreachable", "arm_plane", i);
                double cosine = rhs / amplitude;
                if (Math.Abs(cosine) > 1 + roundoff)
                    return Failure("unreachable", "arm_plane", i);

                double offset = Math.Acos(Math.Clamp(cosine, -1, 1));
                double phase = Math.Atan2(vertical, horizontal);
                double angle = (phase + (armBranches![i] == "plus" ? offset : -offset)) * (180 / Math.PI);
                double low = geometry.MinAnglesDeg[i], high = geometry.MaxAnglesDeg[i];
                double representative = low + PositiveModulo(angle - Math.IEEERemainder(low, 360), 360);
                if (representative > high + 1e-10 && representative - 360 >= low - 1e-10)
                    representative -= 360;
                if (!double.IsFinite(representative) || representative > high + 1e-10)
                    return Failure("axis_limit", "selected_arm_branch_outside_limits", i);
                solvedAngles[i] = Math.Clamp(representative, low, high);
            }
        }
        else
        {
            for (int i = 0; i < 3; i++)
                if (solvedAngles[i] < geometry.MinAnglesDeg[i] || solvedAngles[i] > geometry.MaxAnglesDeg[i])
                    return Failure("axis_limit", "command_outside_limits", i);
        }

        V[] elbows = Enumerable.Range(0, 3).Select(i =>
        {
            var (sin, cos) = Math.SinCos(Math.IEEERemainder(solvedAngles[i], 360) * (Math.PI / 180));
            return radial[i] * (b + arm * cos) + new V(0, 0, -arm * sin);
        }).ToArray();
        V[] spheres = Enumerable.Range(0, 3).Select(i => elbows[i] - radial[i] * p).ToArray();
        var plane = Plane(spheres, roundoff);
        if (forward)
        {
            if (plane == null)
                return Failure("singular", "sphere_centers_collinear");
            if (plane.PlanarRadius > rod + roundoff)
                return Failure("unreachable", "spheres_do_not_intersect");
            // Product form avoids subtracting two nearly equal squared lengths at tangency.
            double gap = rod - plane.PlanarRadius;
            double height = gap <= roundoff ? 0 : Math.Sqrt(gap * (rod + plane.PlanarRadius));
            center = plane.Midpoint + plane.Normal * (platformBranch == "negative" ? -height : height);
            reachedBranch = height <= roundoff ? "tangent" : platformBranch;
        }
        else if (plane == null)
            reachedBranch = "singular";
        else
        {
            double signed = (center - plane.Midpoint).Dot(plane.Normal);
            reachedBranch = Math.Abs(signed) <= roundoff ? "tangent" : signed < 0 ? "negative" : "positive";
        }

        var legs = Enumerable.Range(0, 3).Select(i =>
        {
            V anchor = radial[i] * b, platformAnchor = center + radial[i] * p;
            return new
            {
                arm = i + 1, angleDeg = solvedAngles[i], baseAnchorMm = ToWorld(anchor),
                elbowMm = ToWorld(elbows[i]), platformAnchorMm = ToWorld(platformAnchor),
                upperArmErrorMm = ((elbows[i] - anchor).Norm - arm) * scale,
                rodErrorMm = ((platformAnchor - elbows[i]).Norm - rod) * scale
            };
        }).ToArray();
        bool verified = legs.All(leg => Math.Abs(leg.rodErrorMm) <= toleranceMm &&
            Math.Abs(leg.upperArmErrorMm) <= toleranceMm);
        if (verified) motion = new(center * scale, elbows.Select(elbow => elbow * scale).ToArray(), solvedAngles, reachedBranch);
        var nodes = new List<object>
        {
            new { id = "Base", kind = "base" },
            new { id = "DeltaBase", parent = "Base", kind = "fixed", origin = origin.Coordinates, rotation = baseRotation },
            new { id = "Platform", parent = "DeltaBase", kind = "fixed", origin = LocalMm(center) }
        };
        for (int i = 0; i < 3; i++)
        {
            int number = i + 1;
            nodes.Add(new { id = $"BaseAnchor{number}", parent = "DeltaBase", kind = "fixed", origin = LocalMm(radial[i] * b) });
            nodes.Add(new { id = $"Elbow{number}", parent = "DeltaBase", kind = "fixed", origin = LocalMm(elbows[i]) });
            nodes.Add(new { id = $"PlatformAnchor{number}", parent = "Platform", kind = "fixed", origin = LocalMm(radial[i] * p) });
        }

        return new
        {
            schema = "mm.delta-kinematics/1", status = verified ? "closed" : "closure_error", geometry,
            mode = forward ? "forward" : "inverse", anglesDeg = solvedAngles, centerMm = ToWorld(center),
            requestedPlatformBranch = platformBranch, platformBranch = reachedBranch, armBranches,
            toleranceMm, legs, definition = verified ? new { name = "DeltaPose", group = "Robot", nodes } : null,
            staticPose = true
        };

        object Failure(string status, string reason, int? armIndex = null) =>
            new { schema = "mm.delta-kinematics/1", status, reason, arm = armIndex + 1,
                mode = forward ? "forward" : "inverse", platformBranch, armBranches };

        double[] LocalMm(V point) => Finite((point * scale).Coordinates);
        double[] ToWorld(V point) => Finite((origin + new V(
            rotation[0] * point.X + rotation[1] * point.Y + rotation[2] * point.Z,
            rotation[4] * point.X + rotation[5] * point.Y + rotation[6] * point.Z,
            rotation[8] * point.X + rotation[9] * point.Y + rotation[10] * point.Z) * scale).Coordinates);
        V ToLocal(V point)
        {
            V delta = (point - origin) / scale;
            return new(new V(rotation[0], rotation[4], rotation[8]).Dot(delta),
                new V(rotation[1], rotation[5], rotation[9]).Dot(delta),
                new V(rotation[2], rotation[6], rotation[10]).Dot(delta));
        }
    }

    internal static string Bake(KinematicDeltaGeometry geometry, double[][] anglesDeg, string platformBranch,
        int subdivisions, double positionTolerance, double xmlLinearTolerance, double xmlRotaryTolerance,
        double maxRotaryStep, CancellationToken cancellationToken)
    {
        const double angleTolerance = 0.1; // Delta's constraints here concern point coincidence.
        KinematicSolveBake.Validate(anglesDeg?.Length ?? 0, subdivisions, positionTolerance, angleTolerance,
            xmlLinearTolerance, xmlRotaryTolerance, maxRotaryStep);
        if (geometry == null || anglesDeg!.Any(angles => !Triple(angles)))
            throw new McpException("Expected Delta geometry and three finite angles per waypoint.");

        var samples = new List<KinematicSolveBake.Sample>();
        var rodAngles = new (double Yaw, double Pitch)[3];
        for (int i = 0; i <= subdivisions * (anglesDeg!.Length - 1); i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double path = (double)i / subdivisions;
            int segment = Math.Min((int)path, anglesDeg.Length - 2);
            double[] angles = anglesDeg[segment].Zip(anglesDeg[segment + 1], (a, b) => double.Lerp(a, b, path - segment)).ToArray();
            Run(geometry, angles, null, platformBranch, null, positionTolerance / 10, out var pose);
            if (pose == null || pose.Branch != platformBranch)
                throw new McpException(FormattableString.Invariant(
                    $"KINEMATIC_DELTA_PATH_SOLVE: Path={path:G9}; geometry is unreachable, singular, out of travel, or outside closure tolerance."));

            var displacements = new Dictionary<string, double>
            {
                ["PlatformX"] = pose.Center.X, ["PlatformY"] = pose.Center.Y, ["PlatformZ"] = pose.Center.Z
            };
            for (int leg = 0; leg < Radial.Length; leg++)
            {
                V radial = Radial[leg];
                V tangent = new(-radial.Y, radial.X, 0);
                V delta = pose.Center + radial * geometry.PlatformRadiusMm - pose.Elbows[leg];
                var (sin, cos) = Math.SinCos(Math.IEEERemainder(pose.Angles[leg], 360) * (Math.PI / 180));
                // Invert the upper arm's rotary transform and its initial radial frame.
                double x = cos * delta.Dot(radial) - sin * delta.Z;
                double y = delta.Dot(tangent);
                double z = sin * delta.Dot(radial) + cos * delta.Z;
                double horizontal = double.Hypot(x, y);
                double yaw = horizontal <= 1e-12 * geometry.RodMm ? rodAngles[leg].Yaw : Math.Atan2(y, x) * (180 / Math.PI);
                double pitch = Math.Atan2(-z, horizontal) * (180 / Math.PI);
                var previous = rodAngles[leg];
                var first = (Yaw: Nearest(yaw, previous.Yaw), Pitch: Nearest(pitch, previous.Pitch));
                var second = (Yaw: Nearest(yaw + 180, previous.Yaw), Pitch: Nearest(180 - pitch, previous.Pitch));
                rodAngles[leg] = i == 0 || Change(first, previous) <= Change(second, previous) ? first : second;
                int index = leg + 1;
                displacements.Add($"UpperArm{index}", pose.Angles[leg]);
                displacements.Add($"RodYaw{index}", rodAngles[leg].Yaw);
                displacements.Add($"RodPitch{index}", rodAngles[leg].Pitch);
            }
            samples.Add(new(path, displacements));
        }

        var nodes = new List<object>
        {
            new { id = "Base", kind = "base" },
            new { id = "DeltaBase", parent = "Base", kind = "fixed", origin = geometry.BaseOriginMm ?? [0, 0, 0],
                rotation = geometry.BaseRotationDeg ?? [0, 0, 0] },
            Axis("PlatformX", "DeltaBase", "linear", [1, 0, 0]),
            Axis("PlatformY", "PlatformX", "linear", [0, 1, 0]),
            Axis("PlatformZ", "PlatformY", "linear", [0, 0, 1]),
            new { id = "Platform", parent = "PlatformZ", kind = "fixed" }
        };
        var closures = new KinematicClosure[3];
        for (int leg = 0; leg < Radial.Length; leg++)
        {
            int number = leg + 1;
            string anchor = $"BaseAnchor{number}", arm = $"UpperArm{number}", yaw = $"RodYaw{number}",
                pitch = $"RodPitch{number}", tip = $"RodTip{number}", socket = $"PlatformAnchor{number}";
            V radial = Radial[leg];
            nodes.Add(new { id = anchor, parent = "DeltaBase", kind = "fixed",
                origin = (radial * geometry.BaseRadiusMm).Coordinates, rotation = new[] { 0d, 0d, 120d * leg } });
            nodes.Add(Axis(arm, anchor, "rotary", [0, 1, 0]));
            nodes.Add(Axis(yaw, arm, "rotary", [0, 0, 1], [geometry.UpperArmMm, 0, 0]));
            nodes.Add(Axis(pitch, yaw, "rotary", [0, 1, 0]));
            nodes.Add(new { id = tip, parent = pitch, kind = "fixed", origin = new[] { geometry.RodMm, 0, 0 } });
            nodes.Add(new { id = socket, parent = "Platform", kind = "fixed", origin = (radial * geometry.PlatformRadiusMm).Coordinates });
            closures[leg] = new(tip, socket, [0, 0, 0]);
        }

        var definition = JsonSerializer.SerializeToElement(new { name = "DeltaPath", group = "Robot", nodes });
        return KinematicSolveBake.Run(definition, KinematicTree.Parse(definition), closures, samples, positionTolerance,
            angleTolerance, xmlLinearTolerance, xmlRotaryTolerance, maxRotaryStep, cancellationToken);

        static double Nearest(double angle, double previous) => previous + Math.IEEERemainder(angle - previous, 360);
        static double Change((double Yaw, double Pitch) a, (double Yaw, double Pitch) b) =>
            double.Hypot(a.Yaw - b.Yaw, a.Pitch - b.Pitch);
        static object Axis(string id, string parent, string kind, double[] direction, double[]? origin = null) =>
            new { id, parent, kind, address = id, direction, min = -1d, max = 1d, origin = origin ?? [0, 0, 0] };
    }

    private static double PositiveModulo(double value, double divisor)
    {
        double result = value % divisor;
        return result < 0 ? result + divisor : result;
    }

    private static bool Triple(double[]? items) => items is { Length: 3 } && items.All(double.IsFinite);

    private static V ToVector(double[] a) => new(a[0], a[1], a[2]);

    private static double[] Finite(double[] values) => values.All(double.IsFinite) ? values :
        throw new McpException("Delta coordinates exceed the numeric range.");

    private static SpherePlane? Plane(V[] sphere, double epsilon)
    {
        V first = sphere[1] - sphere[0], second = sphere[2] - sphere[0];
        double d = first.Norm;
        if (d <= epsilon) return null;
        V x = first / d;
        double i = x.Dot(second);
        V yVector = second - x * i;
        double j = yVector.Norm;
        if (j <= epsilon) return null;
        V y = yVector / j;
        double cx = d / 2, cy = (i * (i - d) + j * j) / (2 * j);
        return new(sphere[0] + x * cx + y * cy, x.Cross(y), double.Hypot(cx, cy));
    }
}
