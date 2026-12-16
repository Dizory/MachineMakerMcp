using System.Numerics;

namespace MachineMakerMcp;

internal sealed partial class KinematicExpression
{
    internal sealed record HarmonicArgument(Exact Amplitude, Exact PiSlope, Exact PhaseInPi, bool Sine);
    private sealed record ExactForm(Exact Constant, Exact Slope, Exact PiConstant, Exact PiSlope, HarmonicArgument[] Terms)
    {
        internal bool IsRationalConstant => Slope.IsZero && PiConstant.IsZero && PiSlope.IsZero && Terms.Length == 0;
        internal bool IsPiConstant => Constant.IsZero && Slope.IsZero && PiSlope.IsZero && Terms.Length == 0;

        internal ExactForm Scale(Exact scale) => new(Constant * scale, Slope * scale, PiConstant * scale, PiSlope * scale,
            Terms.Select(term => term with { Amplitude = term.Amplitude * scale }).ToArray());

        internal ExactForm Add(ExactForm right) => new(Constant + right.Constant, Slope + right.Slope,
            PiConstant + right.PiConstant, PiSlope + right.PiSlope, [.. Terms, .. right.Terms]);
    }

    internal bool TryNativeForm(out Exact slope, out HarmonicArgument[] terms)
    {
        var form = Normalize(_root);
        if (form == null || !form.PiSlope.IsZero)
        {
            slope = default;
            terms = [];
            return false;
        }
        slope = form.Slope;
        terms = form.Terms.Where(term => !term.Amplitude.IsZero).ToArray();
        return true;
    }

    internal bool UsesInput => HasInput(_root);

    private static bool HasInput(Node node) => node.Operation == Op.Input ||
        node.Left is { } left && HasInput(left) || node.Right is { } right && HasInput(right);

    private static ExactForm? Normalize(Node node)
    {
        if (node.Operation == Op.Input) return new(default, Exact.One, default, default, []);
        if (node.Operation == Op.Pi) return new(default, default, Exact.One, default, []);
        if (node.Operation == Op.Constant) return new(Exact.FromDouble(node.Number), default, default, default, []);
        if (Normalize(node.Left!) is not { } left) return null;
        switch (node.Operation)
        {
            case Op.Negate: return left.Scale(-Exact.One);
            case Op.Power when node.Number == 1: return left;
            case Op.Sin or Op.Cos when left.Constant.IsZero && left.Slope.IsZero && left.Terms.Length == 0:
                return new(default, default, default, default,
                    [new(Exact.One, left.PiSlope, left.PiConstant, node.Operation == Op.Sin)]);
            case Op.Add or Op.Subtract or Op.Multiply or Op.Divide:
                if (Normalize(node.Right!) is not { } right) return null;
                return node.Operation switch
                {
                    Op.Add => left.Add(right),
                    Op.Subtract => left.Add(right.Scale(-Exact.One)),
                    Op.Multiply when left.IsRationalConstant => right.Scale(left.Constant),
                    Op.Multiply when right.IsRationalConstant => left.Scale(right.Constant),
                    Op.Multiply when left.IsPiConstant => MultiplyByPi(right, left.PiConstant),
                    Op.Multiply when right.IsPiConstant => MultiplyByPi(left, right.PiConstant),
                    Op.Divide when right.IsRationalConstant && !right.Constant.IsZero => left.Scale(Exact.One / right.Constant),
                    _ => null
                };
            default: return null;
        }

        static ExactForm? MultiplyByPi(ExactForm form, Exact multiplier) =>
            form.PiConstant.IsZero && form.PiSlope.IsZero && form.Terms.Length == 0
                ? new(default, default, form.Constant * multiplier, form.Slope * multiplier, []) : null;
    }

    internal readonly record struct Exact
    {
        internal BigInteger Numerator { get; }
        private readonly BigInteger _denominator;
        internal BigInteger Denominator => IsZero ? BigInteger.One : _denominator;
        internal bool IsZero => Numerator.IsZero;
        internal static Exact One => new(1, 1);

        private Exact(BigInteger numerator, BigInteger denominator)
        {
            var reduced = KinematicLaw.Reduce(denominator.Sign < 0 ? -numerator : numerator, BigInteger.Abs(denominator));
            Numerator = reduced.Numerator;
            _denominator = Numerator.IsZero ? default : reduced.Denominator;
        }

        internal static Exact FromDouble(double value)
        {
            var ratio = KinematicLaw.BinarySlope(value);
            return new(ratio.Numerator, ratio.Denominator);
        }

        public static Exact operator -(Exact value) => new(-value.Numerator, value.Denominator);
        public static Exact operator +(Exact a, Exact b) => new(
            a.Numerator * b.Denominator + b.Numerator * a.Denominator, a.Denominator * b.Denominator);
        public static Exact operator *(Exact a, Exact b) => new(a.Numerator * b.Numerator, a.Denominator * b.Denominator);
        public static Exact operator /(Exact a, Exact b) => new(a.Numerator * b.Denominator, a.Denominator * b.Numerator);

        internal bool TryNativeScale(out double result)
        {
            result = 0;
            if (!Denominator.IsPowerOfTwo || BigInteger.Abs(Numerator).GetBitLength() > 128) return false;
            result = Math.ScaleB((double)Numerator, -((int)Denominator.GetBitLength() - 1));
            return float.IsFinite((float)result) && (double)(float)result == result && FromDouble(result) == this;
        }
    }
}
