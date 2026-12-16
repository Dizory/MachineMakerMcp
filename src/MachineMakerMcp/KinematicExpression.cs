using System.Globalization;
using ModelContextProtocol;
using Interval = MachineMakerMcp.KinematicInterval;

namespace MachineMakerMcp;

internal sealed partial class KinematicExpression
{
    private const int MaxLength = 512;
    private const int MaxNodes = 96;
    private const int MaxNesting = 24;
    private const int MaxPower = 16;
    private const int MaxIntervals = 1023;
    private const int MaxSubdivisionDepth = 20;
    private readonly Node _root;
    private readonly string _path;

    internal readonly record struct Certificate(double Min, double Max, double Slope, double Curvature, double Rounding);

    internal KinematicExpression(string text, string path)
    {
        _path = path;
        if (text.Length > MaxLength) throw Error($"formula exceeds {MaxLength} characters");
        _root = new Parser(text, path).Parse();
    }

    internal double Evaluate(double x)
    {
        try
        {
            double result = _root.Evaluate(x);
            return double.IsFinite(result) ? result : throw new ArithmeticException("nonfinite formula value");
        }
        catch (ArithmeticException ex)
        {
            throw Error(ex.Message);
        }
    }

    internal double Derivative(double x) => Certify(x, x).FirstEstimate;

    internal Certificate Bounds(double min, double max, double lower = double.NegativeInfinity,
        double upper = double.PositiveInfinity) => Certify(min, max, lower, upper).Certificate;

    private (Certificate Certificate, double FirstEstimate) Certify(double min, double max,
        double lower = double.NegativeInfinity, double upper = double.PositiveInfinity)
    {
        var pending = new Stack<(double Min, double Max, int Depth)>();
        pending.Push((min, max, 0));
        int remaining = MaxIntervals;
        double low = double.PositiveInfinity, high = double.NegativeInfinity;
        double slope = 0, curvature = 0, rounding = 0, first = 0;
        while (pending.TryPop(out var interval))
        {
            if (remaining-- == 0)
                throw Error("cannot certify the formula within the interval work limit");
            string reason;
            try
            {
                var result = _root.Bound(new(interval.Min, interval.Max));
                if (result.Value.Min >= lower && result.Value.Max <= upper)
                {
                    low = Math.Min(low, result.Value.Min);
                    high = Math.Max(high, result.Value.Max);
                    slope = Math.Max(slope, result.First.Magnitude);
                    curvature = Math.Max(curvature, result.Second.Magnitude);
                    rounding = Math.Max(rounding, result.Rounding.Max);
                    first = result.First.Min / 2 + result.First.Max / 2;
                    continue;
                }
                reason = "cannot enclose the source travel within the driven axis limits";
            }
            catch (ArithmeticException ex)
            {
                reason = ex.Message;
            }

            double middle = interval.Min / 2 + interval.Max / 2;
            if (interval.Depth == MaxSubdivisionDepth || middle <= interval.Min || middle >= interval.Max)
                throw Error("cannot certify the formula on the source interval: " + reason);
            pending.Push((middle, interval.Max, interval.Depth + 1));
            pending.Push((interval.Min, middle, interval.Depth + 1));
        }
        return (new(low, high, slope, curvature, rounding), first);
    }

    private McpException Error(string message) => new($"KINEMATIC_DRIVE: {_path}: {message}");

    private enum Op { Constant, Pi, Input, Negate, Add, Subtract, Multiply, Divide, Power, Sin, Cos, Sqrt, Tan, Asin, Acos, Atan }

    // Half-angle reduction keeps |t| below 0.2. The alternating expansion
    // through t^25 has a remainder bounded by 0.2^27 / 27 < 6e-21.
    private static Interval InverseAt(Op operation, double x)
    {
        if (!double.IsFinite(x) || Math.Abs(x) > (operation == Op.Atan ? 1e12 : 1))
            throw new ArithmeticException("inverse angle argument outside supported domain");
        var t = Interval.Point(x);
        bool arc = operation != Op.Atan;
        if (arc) t /= One + (One - t.Square()).Sqrt();
        for (int i = 0; i < 3; i++) t /= One + (One + t.Square()).Sqrt();
        if (t.Magnitude > 0.2) throw new ArithmeticException("angle reduction failed");
        var square = t.Square();
        var sum = Zero;
        for (int k = 25; k > 0; k -= 2) sum = One / Interval.Point(k) - square * sum;
        var angle = (t * sum + new Interval(-6e-21, 6e-21)) * Interval.Point(arc ? 16 : 8);
        return operation == Op.Acos ? new Interval(Math.PI/2, Math.BitIncrement(Math.PI/2)) - angle : angle;
    }

    private static double Inverse(Op operation, double x)
    {
        var bound = InverseAt(operation, x);
        return bound.Min/2 + bound.Max/2;
    }

    private sealed record Node(Op Operation, double Number = 0, Node? Left = null, Node? Right = null)
    {
        internal double Evaluate(double x)
        {
            if (Operation is Op.Constant or Op.Pi) return Number;
            if (Operation == Op.Input) return x;
            double a = Left!.Evaluate(x);
            double result = Operation switch
            {
                Op.Negate => -a,
                Op.Add => a + Right!.Evaluate(x),
                Op.Subtract => a - Right!.Evaluate(x),
                Op.Multiply => a * Right!.Evaluate(x),
                Op.Divide => a / Right!.Evaluate(x),
                Op.Power => Power(a, (int)Number),
                Op.Sin => KinematicTrigonometry.Evaluate(a, sine: true),
                Op.Cos => KinematicTrigonometry.Evaluate(a, sine: false),
                Op.Tan => KinematicTrigonometry.Evaluate(a, true) / KinematicTrigonometry.Evaluate(a, false),
                Op.Atan or Op.Asin or Op.Acos => Inverse(Operation, a),
                Op.Sqrt => Math.Sqrt(a),
                _ => throw new InvalidOperationException()
            };
            return double.IsFinite(result) ? result : throw new ArithmeticException("nonfinite formula value");
        }

        internal Jet Bound(Interval x)
        {
            if (Operation == Op.Constant) return new(Interval.Point(Number), Zero, Zero, Zero);
            if (Operation == Op.Pi)
            {
                double upper = Math.BitIncrement(Number);
                return new(new Interval(Number, upper), Zero, Zero, Interval.Point(upper - Number));
            }
            if (Operation == Op.Input) return new(x, One, Zero, Zero);
            var a = Left!.Bound(x);
            return Operation switch
            {
                Op.Negate => new(-a.Value, -a.First, -a.Second, a.Rounding),
                Op.Add => Jet.Sum(a, Right!.Bound(x)),
                Op.Subtract => Jet.Sum(a, Right!.Bound(x), subtract: true),
                Op.Multiply => Jet.Product(a, Right!.Bound(x)),
                Op.Divide => Jet.Quotient(a, Right!.Bound(x)),
                Op.Power => Power(a, (int)Number),
                Op.Sin => a.Trig(sine: true),
                Op.Cos => a.Trig(sine: false),
                Op.Tan => Jet.Quotient(a.Trig(true), a.Trig(false)),
                Op.Atan or Op.Asin or Op.Acos => a.Arc(Operation),
                Op.Sqrt => a.Sqrt(),
                _ => throw new InvalidOperationException()
            };
        }
    }

    private static double Power(double a, int power)
    {
        if (power == 0) return 1;
        if (power == 1) return a;
        double half = Power(a, power / 2);
        double square = half * half;
        return power % 2 == 0 ? square : square * a;
    }

    private static Jet Power(Jet a, int power)
    {
        if (power == 0) return new(One, Zero, Zero, Zero);
        if (power == 1) return a;
        var half = Power(a, power / 2);
        var square = Jet.Product(half, half, square: true);
        return power % 2 == 0 ? square : Jet.Product(square, a);
    }

    private static readonly Interval Zero = Interval.Point(0);
    private static readonly Interval One = Interval.Point(1);
    private static readonly Interval Two = Interval.Point(2);
    private static Interval Magnitude(Interval value) => Interval.Point(value.Magnitude);

    // Rounding tracks the discrepancy between point evaluation and the real formula,
    // including the amplification of errors in intermediate values.
    private readonly record struct Jet(Interval Value, Interval First, Interval Second, Interval Rounding)
    {
        internal static Jet Sum(Jet a, Jet b, bool subtract = false)
        {
            var value = subtract ? a.Value - b.Value : a.Value + b.Value;
            return new(value, subtract ? a.First - b.First : a.First + b.First,
                subtract ? a.Second - b.Second : a.Second + b.Second,
                a.Rounding + b.Rounding + Round(value));
        }

        internal static Jet Product(Jet a, Jet b, bool square = false)
        {
            var value = square ? a.Value.Square() : a.Value * b.Value;
            return new(value, a.First * b.Value + a.Value * b.First,
                a.Second * b.Value + Two * a.First * b.First + a.Value * b.Second,
                Magnitude(a.Value) * b.Rounding + Magnitude(b.Value) * a.Rounding + Round(value));
        }

        internal static Jet Quotient(Jet a, Jet b)
        {
            var value = a.Value / b.Value;
            var first = (a.First - value * b.First) / b.Value;
            return new(value, first, (a.Second - value * b.Second - Two * first * b.First) / b.Value,
                (a.Rounding + Magnitude(value) * b.Rounding) / Interval.Point(b.Value.DistanceFromZero) + Round(value));
        }

        internal Jet Trig(bool sine)
        {
            var (sin, cos) = KinematicTrigonometry.Bounds(Value);
            var value = sine ? sin : cos;
            var factor = sine ? cos : -sin;
            return new(value, factor * First, factor * Second - value * First.Square(),
                Rounding + Interval.Point(KinematicTrigonometry.Rounding(Value.Magnitude)));
        }

        internal Jet Arc(Op operation)
        {
            var lo = InverseAt(operation, Value.Min);
            var hi = InverseAt(operation, Value.Max);
            var value = operation == Op.Acos ? new Interval(hi.Min, lo.Max) : new Interval(lo.Min, hi.Max);
            Interval slope, curvature;
            if (operation == Op.Atan)
            {
                slope = One / (One + Value.Square());
                curvature = -Two * Value * slope.Square();
            }
            else
            {
                var radial = One - Value.Square();
                if (radial.Min <= 0) throw new ArithmeticException("inverse angle derivative may be singular");
                slope = (operation == Op.Acos ? -One : One) / radial.Sqrt();
                curvature = Value * slope / radial;
            }
            return new(value, slope * First, curvature * First.Square() + slope * Second,
                Magnitude(slope) * Rounding + Interval.Point(Math.ScaleB(1, -40)));
        }

        internal Jet Sqrt()
        {
            var value = Value.Sqrt();
            if (Value == Zero && First == Zero && Second == Zero) return new(Zero, Zero, Zero, Zero);
            if (value.Min <= 0) throw new ArithmeticException("square root derivative may be singular");
            var denominator = Two * value;
            var first = First / denominator;
            return new(value, first, (Second - Two * first.Square()) / denominator,
                Rounding / Interval.Point(denominator.Min) + Round(value));
        }

        private static Interval Round(Interval value) => value.Magnitude == 0 ? Zero :
            Interval.Point(Math.BitIncrement(Math.ScaleB(value.Magnitude, -52)));
    }

    private sealed class Parser(string text, string path)
    {
        private int _position;
        private int _nodes;

        internal Node Parse()
        {
            var node = Sum(0);
            SkipSpace();
            if (_position != text.Length) throw Error("unexpected token");
            return node;
        }

        private Node Sum(int depth)
        {
            var node = Product(depth);
            while (true)
            {
                if (Take('+')) node = Make(Op.Add, node, Product(depth));
                else if (Take('-')) node = Make(Op.Subtract, node, Product(depth));
                else return node;
            }
        }

        private Node Product(int depth)
        {
            var node = Unary(depth);
            while (true)
            {
                if (Take('*')) node = Make(Op.Multiply, node, Unary(depth));
                else if (Take('/')) node = Make(Op.Divide, node, Unary(depth));
                else return node;
            }
        }

        private Node Unary(int depth)
        {
            if (depth > MaxNesting) throw Error($"formula nesting exceeds {MaxNesting}");
            if (Take('-')) return Make(Op.Negate, Unary(depth + 1));
            if (Take('+')) return Unary(depth + 1);
            var node = Atom(depth);
            if (!Take('^')) return node;
            SkipSpace();
            var exponent = Digits();
            if (!int.TryParse(exponent, NumberStyles.None, CultureInfo.InvariantCulture, out int power) || power > MaxPower)
                throw Error($"expected an integer power from 0 to {MaxPower}");
            return Make(Op.Power, node, number: power);
        }

        private Node Atom(int depth)
        {
            if (Take('('))
            {
                var group = Sum(depth + 1);
                Expect(')');
                return group;
            }
            if (_position < text.Length && char.IsAsciiLetter(text[_position]))
            {
                int start = _position;
                while (_position < text.Length && char.IsAsciiLetter(text[_position])) _position++;
                string name = text[start.._position];
                switch (name)
                {
                    case "x": return Make(Op.Input);
                    case "pi": return Make(Op.Pi, number: Math.PI);
                    case "e": return Make(Op.Constant, number: Math.E);
                }

                var op = name switch
                {
                    "sin" => Op.Sin,
                    "cos" => Op.Cos,
                    "tan" => Op.Tan,
                    "asin" => Op.Asin,
                    "acos" => Op.Acos,
                    "atan" => Op.Atan,
                    "sqrt" => Op.Sqrt,
                    _ => throw Error("unknown formula name")
                };
                Expect('(');
                var argument = Sum(depth + 1);
                Expect(')');
                return Make(op, argument);
            }

            int begin = _position;
            int digits = Digits().Length;
            if (TakeRaw('.')) digits += Digits().Length;
            if (digits == 0) throw Error("expected a number, x, a function or a parenthesis");
            if (TakeRaw('e') || TakeRaw('E'))
            {
                if (!TakeRaw('+')) TakeRaw('-');
                if (Digits().IsEmpty) throw Error("expected exponent digits");
            }
            if (!double.TryParse(text.AsSpan(begin, _position - begin), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number))
                throw Error("expected a finite number");
            return Make(Op.Constant, number: number);
        }

        private ReadOnlySpan<char> Digits()
        {
            int start = _position;
            while (_position < text.Length && char.IsAsciiDigit(text[_position])) _position++;
            return text.AsSpan(start, _position - start);
        }

        private Node Make(Op op, Node? left = null, Node? right = null, double number = 0)
        {
            if (++_nodes > MaxNodes) throw Error($"formula exceeds {MaxNodes} syntax nodes");
            return new(op, number, left, right);
        }

        private void Expect(char token)
        {
            if (!Take(token)) throw Error($"expected '{token}'");
        }

        private bool Take(char token)
        {
            SkipSpace();
            return TakeRaw(token);
        }

        private bool TakeRaw(char token)
        {
            if (_position == text.Length || text[_position] != token) return false;
            _position++;
            return true;
        }

        private void SkipSpace()
        {
            while (_position < text.Length && char.IsWhiteSpace(text[_position])) _position++;
        }

        private McpException Error(string message) =>
            new($"KINEMATIC_DRIVE: {path}: {message} at character {_position + 1}");
    }
}
