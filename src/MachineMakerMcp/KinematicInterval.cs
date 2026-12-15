namespace MachineMakerMcp;

// Each operation encloses its real result and the result rounded to binary64.
internal readonly record struct KinematicInterval
{
    // At and above this magnitude, a nonzero binary64 product residual cannot
    // be smaller than the least positive subnormal (two 53-bit significands).
    private static readonly double ExactResidualFloor = Math.ScaleB(1, -968);

    internal KinematicInterval(double min, double max)
    {
        if (!double.IsFinite(min) || !double.IsFinite(max) || min > max)
            throw new ArithmeticException("interval exceeds the finite numeric range");
        Min = min;
        Max = max;
    }

    internal double Min { get; }
    internal double Max { get; }
    internal double Magnitude => Math.Max(Math.Abs(Min), Math.Abs(Max));
    internal double DistanceFromZero => Min > 0 ? Min : Max < 0 ? -Max : 0;
    internal static KinematicInterval Point(double value) => new(value, value);

    public static KinematicInterval operator -(KinematicInterval a) => new(-a.Max, -a.Min);
    public static KinematicInterval operator +(KinematicInterval a, KinematicInterval b) =>
        new(Sum(a.Min, b.Min, false), Sum(a.Max, b.Max, true));
    public static KinematicInterval operator -(KinematicInterval a, KinematicInterval b) => a + -b;

    public static KinematicInterval operator *(KinematicInterval a, KinematicInterval b)
    {
        if (a.Magnitude == 0 || b.Magnitude == 0) return Point(0);
        var (p, q, r, s) = (Product(a.Min, b.Min), Product(a.Min, b.Max),
            Product(a.Max, b.Min), Product(a.Max, b.Max));
        return new(Math.Min(Math.Min(p.Min, q.Min), Math.Min(r.Min, s.Min)),
            Math.Max(Math.Max(p.Max, q.Max), Math.Max(r.Max, s.Max)));
    }

    public static KinematicInterval operator /(KinematicInterval a, KinematicInterval b)
    {
        if (b.DistanceFromZero == 0) throw new ArithmeticException("denominator may be zero");
        var (p, q, r, s) = (Quotient(a.Min, b.Min), Quotient(a.Min, b.Max),
            Quotient(a.Max, b.Min), Quotient(a.Max, b.Max));
        return new(Math.Min(Math.Min(p.Min, q.Min), Math.Min(r.Min, s.Min)),
            Math.Max(Math.Max(p.Max, q.Max), Math.Max(r.Max, s.Max)));
    }

    internal KinematicInterval Square() =>
        new(Product(DistanceFromZero, DistanceFromZero).Min, Product(Magnitude, Magnitude).Max);

    internal KinematicInterval Sqrt()
    {
        if (Min < 0) throw new ArithmeticException("square root argument may be negative");
        return new(Root(Min).Min, Root(Max).Max);
    }

    private static double Sum(double a, double b, bool upper)
    {
        if (Math.Abs(b) > Math.Abs(a)) (a, b) = (b, a);
        double sum = a + b;
        double error = b - (sum - a); // FastTwoSum
        return upper
            ? error > 0 ? Math.BitIncrement(sum) : sum
            : error < 0 ? Math.BitDecrement(sum) : sum;
    }

    private static KinematicInterval Product(double a, double b)
    {
        double value = a * b;
        if (a == 0 || b == 0 || Math.Abs(a) == 1 || Math.Abs(b) == 1)
            return Point(value);
        double error = Math.FusedMultiplyAdd(a, b, -value);
        return Directed(value, error, Math.Abs(value) < ExactResidualFloor,
            Math.CopySign(1, a) == Math.CopySign(1, b));
    }

    private static KinematicInterval Quotient(double a, double b)
    {
        double value = a / b;
        if (a == 0 || Math.Abs(b) == 1 || Math.Abs(a) == Math.Abs(b))
            return Point(value);
        double error = Math.FusedMultiplyAdd(-value, b, a);
        if (b < 0) error = -error;
        return Directed(value, error, Math.Abs(a) < ExactResidualFloor,
            Math.CopySign(1, a) == Math.CopySign(1, b));
    }

    private static KinematicInterval Root(double a)
    {
        double value = Math.Sqrt(a);
        if (a == 0) return Point(0);
        return Directed(value, Math.FusedMultiplyAdd(-value, value, a),
            a < ExactResidualFloor, true);
    }

    private static KinematicInterval Directed(double value, double error, bool possibleUnderflow, bool positive)
    {
        if (!double.IsFinite(value)) throw new ArithmeticException("nonfinite arithmetic result");
        double min = error < 0 || error == 0 && possibleUnderflow ? Math.BitDecrement(value) : value;
        double max = error > 0 || error == 0 && possibleUnderflow ? Math.BitIncrement(value) : value;
        return positive ? new(Math.Max(0, min), max) : new(min, Math.Min(0, max));
    }
}
