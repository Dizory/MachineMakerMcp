using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed record KinematicRotaryJoint(double Scale, double[] Direction);

internal sealed partial record KinematicHarmonicApproximation
{
    internal KinematicRotaryJoint[] RotaryJoints { get; init; } = [];
}

internal static class KinematicRotary
{
    internal static KinematicHarmonicApproximation Fit(
        KinematicNode node, KinematicNode root, double tolerance, int capacity)
    {
        var drive = node.Drive!;
        double minimum = Math.Min(root.Min, Math.Min(root.Home, root.Design));
        double maximum = Math.Max(root.Max, Math.Max(root.Home, root.Design));
        if (minimum == maximum)
            return new(minimum, maximum, 0, []);
        if (tolerance >= 180)
            throw new McpException($"KINEMATIC_DRIVE_XML_APPROXIMATION: {node.Id}: use an orientation tolerance below 180 degrees");

        var certificate = new KinematicRotaryCertificate(node, root, minimum, maximum, tolerance);
        if (certificate.IsConstant && Certify([], []) is { } constant)
            return constant;

        var axis = node.Direction;
        double scale = (float)((drive.Position(maximum) - drive.Position(minimum)) / (maximum - minimum));
        double reach = Math.Max(maximum - root.Design, root.Design - minimum);
        KinematicRotaryJoint? affine = capacity > 0 && IsValidScale(scale)
            ? new(Math.Abs(scale), scale < 0 ? Negate(axis) : axis)
            : null;
        if (affine != null)
        {
            var linear = Certify([], [affine]);
            if (linear != null) return linear;
        }

        if (drive.Law is { IsSine: true } law && drive.Previous?.Nonlinear != true)
        {
            double frequency = (float)(law.Frequency * (drive.Previous?.RootRatio ?? 1));
            if (IsValidScale(frequency))
            {
                double phase = law.AngleAt(drive.Previous?.Position(root.Design) ?? root.Design) / 180;
                var term = new KinematicHarmonic(frequency,
                    law.Amplitude * double.CosPi(phase), law.Amplitude * double.SinPi(phase));
                var direct = TryChain([term], null);
                if (direct != null) return direct;
            }
        }

        foreach (var baseline in affine == null ? new KinematicRotaryJoint?[] { null } : [affine, null])
        {
            int harmonicsCapacity = (capacity - (baseline == null ? 0 : 1)) / 6;
            if (harmonicsCapacity == 0) continue;
            foreach (double fraction in new[] { 0.8, 0.4, 0.2 })
            {
                KinematicHarmonic[] harmonics;
                try
                {
                    harmonics = KinematicHarmonics.Fit(node, root, tolerance * fraction, harmonicsCapacity,
                        baseline == null ? 0 : scale).Harmonics;
                }
                catch (McpException ex) when (ex.Message.StartsWith("KINEMATIC_DRIVE_XML_APPROXIMATION:",
                    StringComparison.Ordinal))
                {
                    break;
                }
                if (harmonics.Any(term => !IsValidScale(term.Frequency))) continue;
                var fitted = TryChain(harmonics, baseline);
                if (fitted != null) return fitted;
            }
        }

        throw new McpException(FormattableString.Invariant(
            $"KINEMATIC_DRIVE_XML_APPROXIMATION: {node.Id}: cannot verify {tolerance:G6} degrees of orientation error using at most {capacity} rotary joints"));

        bool IsValidScale(double value) => (float)value != 0 && float.IsFinite((float)value) &&
            float.IsFinite((float)(value * reach)) &&
            float.IsFinite((float)(value * root.Home)) && float.IsFinite((float)(value * root.Design));

        KinematicHarmonicApproximation? Certify(KinematicHarmonic[] terms, KinematicRotaryJoint[] joints) =>
            certificate.Bound(joints) is { } bound ? new(minimum, maximum, bound, terms) { RotaryJoints = joints } : null;

        KinematicHarmonicApproximation? TryChain(KinematicHarmonic[] terms, KinematicRotaryJoint? baseline)
        {
            if (terms.Length == 0) return null;
            int available = capacity - (baseline == null ? 0 : 1);
            int maxRepeats = available / (6 * terms.Length);
            for (int repeats = 1; repeats <= maxRepeats; repeats = Math.Min(2 * repeats, maxRepeats))
            {
                var joints = new List<KinematicRotaryJoint>();
                if (baseline != null) joints.Add(baseline);
                foreach (var harmonic in terms)
                    AppendTerm(joints, axis, harmonic, repeats);
                var result = Certify(terms, joints.ToArray());
                if (result != null || repeats == maxRepeats) return result;
            }
            return null;
        }
    }

    internal static void AppendTerm(List<KinematicRotaryJoint> joints, double[] axis,
        KinematicHarmonic term, int repeats)
    {
        double amplitude = double.Hypot(term.Sine, term.Cosine);
        if (amplitude == 0) return;
        double horizontal = double.Hypot(axis[0], axis[1]);
        double[] tangent = horizontal == 0 ? [1, 0, 0] : [axis[1] / horizontal, -axis[0] / horizontal, 0];
        double[] normal = [axis[1] * tangent[2] - axis[2] * tangent[1],
            axis[2] * tangent[0] - axis[0] * tangent[2], axis[0] * tangent[1] - axis[1] * tangent[0]];
        double sine = Math.CopySign(1, term.Frequency) * (term.Sine / amplitude);
        double cosine = term.Cosine / amplitude;
        double tilt = (amplitude / repeats) * (Math.PI / 720);
        for (int i = 0; i < repeats; i++)
        {
            // A pair about n*cos(δ) ± v*sin(δ), with opposite angles t and -t,
            // has quaternion vector sin(δ)[v sin(t) + (n × v) cos(δ)(1 − cos(t))].
            // Rotating the middle pair's axes by π around the follower cancels the
            // transverse first-order term. The symmetric outer half-pairs cancel
            // the second-order term. The full composition is certified separately.
            Pair(tilt / 2, 1);
            Pair(tilt, -1);
            Pair(tilt / 2, 1);
        }

        void Pair(double amount, int mirror)
        {
            var (sinTilt, cosTilt) = Math.SinCos(amount);
            var first = new double[3];
            var second = new double[3];
            for (int j = 0; j < 3; j++)
            {
                double common = mirror * normal[j] * cosTilt;
                double skew = (sine * axis[j] + mirror * cosine * tangent[j]) * sinTilt;
                first[j] = common + skew;
                // Encode the counter-rotation in the direction because the editor
                // can read Scale as a magnitude.
                second[j] = -common + skew;
            }
            joints.Add(new(Math.Abs(term.Frequency), Normalize(first)));
            joints.Add(new(Math.Abs(term.Frequency), Normalize(second)));
        }
    }

    private static double[] Normalize(double[] axis)
    {
        double length = double.Hypot(double.Hypot(axis[0], axis[1]), axis[2]);
        return [axis[0] / length, axis[1] / length, axis[2] / length];
    }

    private static double[] Negate(double[] axis) => [-axis[0], -axis[1], -axis[2]];
}
