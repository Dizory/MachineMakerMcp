using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed record KinematicHarmonic(double Frequency, double Sine, double Cosine);

internal sealed record KinematicHarmonicApproximation(
    double Minimum, double Maximum, double MaximumError, KinematicHarmonic[] Harmonics);

internal static class KinematicHarmonics
{
    internal static KinematicHarmonicApproximation Fit(
        KinematicNode node, KinematicNode root, double tolerance, int capacity)
    {
        var drive = node.Drive!;
        McpException Error(string reason) => new($"KINEMATIC_DRIVE_XML_APPROXIMATION: {node.Id}: {reason}");
        if (drive.Law is not { IsSine: false } law || drive.Previous?.Nonlinear == true)
            throw Error("expected a table or polynomial with an affine source");
        if (!double.IsFinite(tolerance) || tolerance <= 0)
            throw Error("expected a positive, finite drive.xmlTolerance");

        double minimum = Math.Min(root.Min, Math.Min(root.Home, root.Design));
        double maximum = Math.Max(root.Max, Math.Max(root.Home, root.Design));
        double width = maximum - minimum;
        if (!double.IsFinite(width))
            throw Error("expected a finite command interval");
        if (width == 0)
            return new(minimum, maximum, 0, []);
        double sourceRatio = drive.Previous?.RootRatio ?? 1;
        double Source(double command) => drive.Previous?.Position(command) ?? command;
        double sourceStart = Source(minimum);
        double sourceEnd = Source(maximum);
        double lo = Math.Min(sourceStart, sourceEnd);
        double hi = Math.Max(sourceStart, sourceEnd);
        double sourceWidth = sourceEnd - sourceStart;
        if (!double.IsFinite(sourceWidth))
            throw Error("the source span exceeds the numeric range for harmonic approximation");
        double curvature = law.CurvatureBound(lo, hi) * Math.Abs(sourceWidth) * Math.Abs(sourceWidth);
        double startSlope = law.EndpointSlope(sourceStart, sourceRatio > 0) * sourceWidth;
        double endSlope = law.EndpointSlope(sourceEnd, sourceRatio < 0) * sourceWidth;
        double SourceAt(double u) => Math.Clamp(Math.FusedMultiplyAdd(sourceWidth, u, sourceStart), lo, hi);
        double Target(double u) => law.Evaluate(SourceAt(u)) - node.Design;
        double start = Target(0);
        double end = Target(1);
        double design = (root.Design - minimum) / width;
        if (!double.IsFinite(curvature) || !double.IsFinite(startSlope) || !double.IsFinite(endSlope))
            throw Error("the law exceeds the numeric range for harmonic approximation");

        // Extend across an equally long return interval. Matching endpoint slopes
        // avoids a discontinuity at the wrap and improves convergence near travel limits.
        const int sampleCount = 4096;
        var samples = new double[sampleCount];
        for (int i = 0; i < samples.Length; i++)
        {
            double u = (i + 0.5) * 2 / samples.Length;
            if (u <= 1)
            {
                samples[i] = Target(u);
                continue;
            }
            double t = u - 1;
            double v = 1 - t;
            samples[i] = end * v * v * (1 + 2 * t) + start * t * t * (1 + 2 * v) +
                endSlope * t * v * v - startSlope * t * t * v;
        }

        var breaks = law.Breakpoints.Where(x => x > lo && x < hi)
            .Select(x => (x - sourceStart) / sourceWidth).Where(u => u > 0 && u < 1)
            .Append(0).Append(1).Distinct().Order().ToArray();
        var terms = new List<KinematicHarmonic>();
        double harmonicCurvature = 0;
        var range = law.Range(lo, hi);
        double rounding = Math.ScaleB(1, -45) * Math.Max(Math.Abs(range.Min), Math.Abs(range.Max));
        rounding += law.MaxSlope(lo, hi) * (Math.ScaleB(Math.Max(Math.Abs(lo), Math.Abs(hi)), -45) +
            Math.Abs(sourceWidth - width * sourceRatio));
        for (int order = 0; order <= capacity; order++)
        {
            if (order > 0)
            {
                double frequency = (float)(order * 180 / width);
                if (!float.IsFinite((float)(2 * frequency)) || frequency == 0) break;
                double sine = 0;
                double cosine = 0;
                for (int i = 0; i < samples.Length; i++)
                {
                    double angle = (i + 0.5) * (2d * order / samples.Length);
                    sine += samples[i] * double.SinPi(angle);
                    cosine += samples[i] * double.CosPi(angle);
                }
                sine *= 2d / samples.Length;
                cosine *= 2d / samples.Length;
                double phase = order * (root.Design - minimum) / width;
                double sinPhase = double.SinPi(phase);
                double cosPhase = double.CosPi(phase);
                var term = new KinematicHarmonic(frequency, sine * cosPhase - cosine * sinPhase,
                    sine * sinPhase + cosine * cosPhase);
                double amplitude = double.Hypot(term.Sine, term.Cosine);
                if (!float.IsFinite((float)amplitude)) break;
                if ((float)(amplitude / 2) != 0)
                {
                    terms.Add(term);
                    double radians = Math.PI * (frequency * width / 180);
                    harmonicCurvature += amplitude * radians * radians;
                    rounding += Math.ScaleB(amplitude, -45);
                }
            }
            double bound = Verify(breaks, tolerance, curvature + harmonicCurvature, rounding, ErrorAt);
            if (bound <= tolerance)
                return new(minimum, maximum, bound, terms.ToArray());
        }

        throw Error(FormattableString.Invariant($"cannot verify tolerance {tolerance:G6} using at most {capacity} harmonics"));

        double ErrorAt(double u)
        {
            double actual = 0;
            foreach (var term in terms)
            {
                double angle = (u - design) * (term.Frequency * width / 180);
                double halfSine = double.SinPi(angle / 2);
                actual += term.Sine * double.SinPi(angle) - 2 * term.Cosine * halfSine * halfSine;
            }
            return Math.Abs(Target(u) - actual);
        }
    }

    private static double Verify(double[] breaks, double tolerance, double curvature, double rounding,
        Func<double, double> error)
    {
        // On each smooth interval, the residual differs from its linear interpolant
        // by at most max |residual''| * intervalWidth² / 8.
        double bound = 0;
        double leftError = error(breaks[0]);
        int remaining = 32768;
        for (int i = 1; i < breaks.Length; i++)
        {
            double rightError = error(breaks[i]);
            bound = Math.Max(bound, Check(breaks[i - 1], leftError, breaks[i], rightError));
            if (!(bound <= tolerance)) return double.PositiveInfinity;
            leftError = rightError;
        }
        return bound;

        double Check(double left, double start, double right, double end)
        {
            double width = right - left;
            double sampled = Math.Max(start, end) + rounding;
            double upper = sampled + curvature * width * width / 8;
            if (upper <= tolerance || sampled > tolerance) return upper;
            double midpoint = left + width / 2;
            if (--remaining <= 0 || midpoint == left || midpoint == right) return upper;
            double midError = error(midpoint);
            double first = Check(left, start, midpoint, midError);
            return first <= tolerance ? Math.Max(first, Check(midpoint, midError, right, end)) : first;
        }
    }
}
