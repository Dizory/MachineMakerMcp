namespace MachineMakerMcp;

internal sealed class KinematicRotaryCertificate(
    KinematicNode node, KinematicNode root, double minimum, double maximum, double tolerance)
{
    private const double Radians = Math.PI / 180;
    private const double Inflation = 1 + 1d / (1L << 40);
    private readonly double _width = maximum - minimum;
    private readonly (double Min, double Max, double Slope, double? Curvature, double Rounding) _target =
        node.Drive!.ApproximationBounds(minimum, maximum);

    internal bool IsConstant => _target.Min == _target.Max;

    internal double? Bound(KinematicRotaryJoint[] joints)
    {
        double chainSlope = 0;
        double pairCurvature = 0;
        double rounding = (_target.Rounding + Math.ScaleB(Math.Abs(node.Design), -45)) * (Radians / 2);
        double reach = Math.Max(Math.Abs(root.Design - minimum), Math.Abs(maximum - root.Design));
        foreach (var joint in joints)
            rounding += Math.ScaleB(reach * joint.Scale * Radians, -45) + Math.ScaleB(1, -36);

        // For each consecutive pair A(u)B(u) of quaternion rotations,
        // (AB)' = A(a+b)B where a and b are their constant pure quaternion
        // generators. Their directions capture the counter-rotation.
        int first = 0;
        if (joints.Length % 2 != 0)
        {
            chainSlope = (joints[0].Scale * _width) * (Radians / 2);
            first = 1;
        }
        for (int i = first; i < joints.Length; i += 2)
        {
            var a = joints[i];
            var b = joints[i + 1];
            double aSpeed = (a.Scale * _width) * (Radians / 2);
            double bSpeed = (b.Scale * _width) * (Radians / 2);
            double speed = double.Hypot(double.Hypot(
                aSpeed * a.Direction[0] + bSpeed * b.Direction[0],
                aSpeed * a.Direction[1] + bSpeed * b.Direction[1]),
                aSpeed * a.Direction[2] + bSpeed * b.Direction[2]) +
                Math.ScaleB(aSpeed + bSpeed, -45);
            chainSlope += speed;
            pairCurvature += (aSpeed + bSpeed) * speed;
        }

        double targetSlope = _target.Slope * (Radians / 2);
        double slope = Inflation * (targetSlope + chainSlope);
        double? curvature = _target.Curvature is { } targetCurvature
            ? Inflation * (targetCurvature * (Radians / 2) + targetSlope * targetSlope +
                pairCurvature + chainSlope * chainSlope)
            : null;
        double threshold = 2 * Math.Sin(tolerance * (Radians / 4));
        if (!double.IsFinite(slope) || !double.IsFinite(rounding) || rounding >= threshold)
            return null;

        // Use the continuous unit quaternion lifts that coincide at design. Their
        // Euclidean residual bounds the SO(3) angle by 4 asin(residual / 2).
        double ErrorAt(double fraction)
        {
            double command = Math.Clamp(Math.FusedMultiplyAdd(_width, fraction, minimum), minimum, maximum);
            var target = Rotation.Around(node.Direction, node.Drive!.Position(command) - node.Design);
            var actual = new Rotation(1, 0, 0, 0);
            foreach (var joint in joints)
                actual *= Rotation.Around(joint.Direction, (command - root.Design) * joint.Scale);
            return target.Distance(actual);
        }

        const int initialIntervals = 32;
        var samples = new double[initialIntervals + 1];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = ErrorAt((double)i / initialIntervals);
            if (!(samples[i] + rounding <= threshold)) return null;
        }
        double bound = 0;
        int remaining = 65536;
        for (int i = 1; i < samples.Length; i++)
        {
            double left = (double)(i - 1) / initialIntervals;
            double right = (double)i / initialIntervals;
            bound = Math.Max(bound, Check(left, samples[i - 1], right, samples[i]));
            if (bound > threshold) return null;
        }
        double degrees = Math.BitIncrement(4 * Math.Asin(bound / 2) / Radians);
        return degrees <= tolerance ? degrees : null;

        double Check(double left, double start, double right, double end)
        {
            // Either endpoint is at most half an interval away. For smooth
            // residuals the interpolation remainder gives a quadratic bound.
            double width = right - left;
            double sampled = Math.Max(start, end) + rounding;
            double remainder = slope * (width / 2);
            if (curvature is { } secondDerivative)
                remainder = Math.Min(remainder, secondDerivative * (width * width / 8));
            double upper = Math.BitIncrement(sampled + remainder);
            if (upper <= threshold || sampled > threshold) return upper;
            double middle = left + width / 2;
            if (--remaining < 0 || middle == left || middle == right) return upper;
            double midError = ErrorAt(middle);
            double firstHalf = Check(left, start, middle, midError);
            return firstHalf <= threshold ? Math.Max(firstHalf, Check(middle, midError, right, end)) : firstHalf;
        }
    }

    private readonly record struct Rotation(double W, double X, double Y, double Z)
    {
        internal static Rotation Around(double[] axis, double degrees)
        {
            double halfTurn = Math.IEEERemainder(degrees, 720) / 360;
            double sine = double.SinPi(halfTurn);
            return new(double.CosPi(halfTurn), sine * axis[0], sine * axis[1], sine * axis[2]);
        }

        public static Rotation operator *(Rotation a, Rotation b) => new(
            a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z,
            a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
            a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
            a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W);

        internal double Distance(Rotation other) =>
            double.Hypot(double.Hypot(W - other.W, X - other.X), double.Hypot(Y - other.Y, Z - other.Z));
    }
}
