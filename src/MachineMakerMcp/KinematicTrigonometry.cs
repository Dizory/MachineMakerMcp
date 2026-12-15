using Interval = MachineMakerMcp.KinematicInterval;

namespace MachineMakerMcp;

internal static class KinematicTrigonometry
{
    private const double MaxArgument = 1_048_576;
    private const double HalfPi = Math.PI / 2;
    private static readonly Interval TrueHalfPi = new(HalfPi, Math.BitIncrement(HalfPi));
    private static readonly Interval Unit = new(-1, 1);
    // At |x| <= 1 the alternating series remainder is at most 1/19!
    // for sin and 1/20! for cos with these degrees.
    private static readonly Interval TaylorRemainder = new(-1e-17, 1e-17);
    private static readonly Interval[] SinCoefficients = Coefficients(1);
    private static readonly Interval[] CosCoefficients = Coefficients(0);

    internal static double Evaluate(double x, bool sine)
    {
        var (sin, cos) = At(x);
        var range = sine ? sin : cos;
        // The interval, rather than a platform libm accuracy assumption, limits
        // the error permitted in the point evaluation.
        return Math.Clamp(sine ? Math.Sin(x) : Math.Cos(x), range.Min, range.Max);
    }

    // A conservative bound on the width of At(x), allowing for the pi/2
    // enclosure, outward rounding of the reduction and Taylor operations.
    internal static double Rounding(double magnitude) => Math.ScaleB(1 + magnitude, -42);

    internal static (Interval Sin, Interval Cos) Bounds(Interval x)
    {
        CheckArgument(x.Magnitude);
        if (x.Min == x.Max) return At(x.Min);
        if (x.Max - x.Min >= 8) return (Unit, Unit);
        var start = At(x.Min);
        var end = At(x.Max);
        double margin = Rounding(x.Magnitude);
        var sin = Extend(start.Sin, end.Sin, margin);
        var cos = Extend(start.Cos, end.Cos, margin);

        // The candidate list adds two quadrants at each end. The true enclosed
        // multiple of pi/2 determines which extrema can lie in the interval.
        int first = (int)Math.Floor(x.Min / HalfPi) - 2;
        int last = (int)Math.Ceiling(x.Max / HalfPi) + 2;
        for (int i = first; i <= last; i++)
        {
            var extremum = Interval.Point(i) * TrueHalfPi;
            if (extremum.Max < x.Min || extremum.Min > x.Max) continue;
            switch (i & 3)
            {
                case 0: cos = new(cos.Min, 1); break;
                case 1: sin = new(sin.Min, 1); break;
                case 2: cos = new(-1, cos.Max); break;
                case 3: sin = new(-1, sin.Max); break;
            }
        }
        return (sin, cos);
    }

    private static Interval Extend(Interval first, Interval last, double margin) =>
        Clamp(new Interval(Math.Min(first.Min, last.Min), Math.Max(first.Max, last.Max)) + new Interval(-margin, margin));

    private static (Interval Sin, Interval Cos) At(double x)
    {
        CheckArgument(Math.Abs(x));
        if (x == 0) return (Interval.Point(0), Interval.Point(1));
        int quadrant = (int)Math.Round(x / HalfPi);
        var reduced = Interval.Point(x) - Interval.Point(quadrant) * TrueHalfPi;
        if (reduced.Magnitude > 1)
            throw new ArithmeticException("cannot certify trigonometric argument reduction");
        var square = reduced.Square();
        var sin = Clamp(reduced * Taylor(square, SinCoefficients) + TaylorRemainder);
        var cos = Clamp(Taylor(square, CosCoefficients) + TaylorRemainder);
        return (quadrant & 3) switch
        {
            0 => (sin, cos),
            1 => (cos, -sin),
            2 => (-sin, -cos),
            _ => (-cos, sin)
        };
    }

    private static Interval Clamp(Interval interval) => new(Math.Max(-1, interval.Min), Math.Min(1, interval.Max));

    private static void CheckArgument(double magnitude)
    {
        if (magnitude > MaxArgument)
            throw new ArithmeticException("trigonometric argument exceeds 1048576 radians");
    }

    private static Interval Taylor(Interval square, Interval[] coefficients)
    {
        var sum = coefficients[^1];
        for (int i = coefficients.Length - 2; i >= 0; i--)
            sum = coefficients[i] + square * sum;
        return sum;
    }

    private static Interval[] Coefficients(int parity)
    {
        var factorial = Interval.Point(1);
        var coefficients = new List<Interval>();
        for (int i = 0; i <= 18; i++)
        {
            if (i > 0) factorial *= Interval.Point(i);
            if (i % 2 != parity) continue;
            coefficients.Add(Interval.Point(coefficients.Count % 2 == 0 ? 1 : -1) / factorial);
        }
        return coefficients.ToArray();
    }
}
