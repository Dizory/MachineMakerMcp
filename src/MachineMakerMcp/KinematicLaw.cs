using System.Numerics;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed class KinematicLaw
{
    private readonly string _path;
    private readonly (double X, double Y)[] _points = [];
    private readonly double[] _coefficients = [];
    private readonly double _amplitude;
    private readonly double _frequency;
    private readonly double _phase;
    private readonly double _offset;
    private readonly KinematicExpression? _expression;

    internal JsonElement Definition { get; }
    internal bool IsSine => _expression == null && _points.Length == 0 && _coefficients.Length == 0;
    internal double Frequency => _frequency;
    internal double Amplitude => _amplitude;
    internal KinematicExpression? Expression => _expression;
    internal bool IsTable => _points.Length != 0;

    internal IEnumerable<double> Breakpoints => _points.Select(point => point.X);

    internal bool TryAffineSlope(double min, double max, out (BigInteger Numerator, BigInteger Denominator) slope)
    {
        ValidateInterval(min, max);
        slope = (0, 1);
        if (min == max)
            return true;
        if (_expression != null)
        {
            if (!_expression.TryNativeForm(out var affine, out var terms) ||
                terms.Any(term => !term.PiSlope.IsZero) || (affine.IsZero && _expression.UsesInput)) return false;
            slope = (affine.Numerator, affine.Denominator);
            return true;
        }
        if (IsSine)
            return _amplitude == 0 || _frequency == 0;
        if (!IsTable)
        {
            slope = _coefficients.Length > 1 ? BinarySlope(_coefficients[1]) : (0, 1);
            return _coefficients.Skip(2).All(coefficient => coefficient == 0);
        }

        BigInteger run = 0;
        BigInteger rise = 0;
        for (int i = 1; i < _points.Length; i++)
        {
            var left = _points[i - 1];
            var right = _points[i];
            if (right.X <= min || left.X >= max)
                continue;
            var dx = BinaryUnits(right.X) - BinaryUnits(left.X);
            var dy = BinaryUnits(right.Y) - BinaryUnits(left.Y);
            if (run.IsZero)
            {
                run = dx;
                rise = dy;
                slope = Reduce(dy, dx);
            }
            else if (dy * run != rise * dx)
                return false;
        }
        return true;
    }

    internal double AffineEvaluationRounding(double min, double max)
    {
        if (!IsTable) return EvaluationRounding(min, max);

        // Interpolation multiplies the full segment endpoint ordinates even
        // when the reachable portion of the segment is close to zero.
        double magnitude = 0;
        for (int i = 1; i < _points.Length; i++)
            if (_points[i].X > min && _points[i - 1].X < max)
                magnitude = Math.Max(magnitude, Math.Max(Math.Abs(_points[i - 1].Y), Math.Abs(_points[i].Y)));
        return Math.ScaleB(magnitude, -45);
    }

    internal static (BigInteger Numerator, BigInteger Denominator) BinarySlope(double value) =>
        Reduce(BinaryUnits(value), BigInteger.One << 1074);

    internal static (BigInteger Numerator, BigInteger Denominator) Reduce(BigInteger numerator, BigInteger denominator)
    {
        var gcd = BigInteger.GreatestCommonDivisor(numerator, denominator);
        return (numerator / gcd, denominator / gcd);
    }

    // One integer unit is the smallest positive binary64 value, 2^-1074.
    private static BigInteger BinaryUnits(double value)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(value);
        int exponent = (int)((bits >> 52) & 0x7ff);
        ulong mantissa = bits & ((1UL << 52) - 1);
        BigInteger magnitude = exponent == 0 ? mantissa : new BigInteger(mantissa | (1UL << 52)) << (exponent - 1);
        return (bits >> 63) == 0 ? magnitude : -magnitude;
    }

    internal double EndpointSlope(double x, bool fromRight)
    {
        ValidateInterval(x, x);
        if (_points.Length == 0) return Derivative(x);
        int index = Array.BinarySearch(_points, (x, 0d), BySource);
        index = index < 0 ? ~index : index + (fromRight ? 1 : 0);
        index = Math.Clamp(index, 1, _points.Length - 1);
        var left = _points[index - 1];
        var right = _points[index];
        return CheckedValue((right.Y - left.Y) / (right.X - left.X));
    }

    internal double CurvatureBound(double min, double max)
    {
        ValidateInterval(min, max);
        if (_expression != null) return _expression.Bounds(min, max).Curvature;
        if (IsSine)
            return CheckedValue(MaxSlope(min, max) * (Math.Abs(_frequency) * (Math.PI / 180)));
        // The caller partitions tables at every knot. A cubic has affine curvature.
        if (_coefficients.Length < 3) return 0;
        double c = 2 * _coefficients[2];
        double d = _coefficients.Length == 4 ? 6 * _coefficients[3] : 0;
        return CheckedValue(Math.Max(Math.Abs(Math.FusedMultiplyAdd(d, min, c)),
            Math.Abs(Math.FusedMultiplyAdd(d, max, c))));
    }

    internal double AngleAt(double x)
    {
        if (!IsSine)
            throw Error("", "angle is available only for a sine law");
        ValidateInterval(x, x);
        return Angle(x);
    }

    internal double EvaluationRounding(double min, double max)
    {
        if (_expression != null) return _expression.Bounds(min, max).Rounding;
        double magnitude = Math.Max(Math.Abs(min), Math.Abs(max));
        if (IsSine)
            return Math.ScaleB(Math.Abs(_amplitude), -45) + Math.ScaleB(Math.Abs(_offset), -45);
        if (IsTable)
        {
            var range = Range(min, max);
            return Math.ScaleB(Math.Max(Math.Abs(range.Min), Math.Abs(range.Max)), -45);
        }
        double bound = 0;
        for (int i = _coefficients.Length - 1; i >= 0; i--)
            bound = Math.FusedMultiplyAdd(bound, magnitude, Math.ScaleB(Math.Abs(_coefficients[i]), -45));
        return bound;
    }

    private KinematicLaw(JsonElement input, string path)
    {
        _path = path;
        var fields = KinematicTree.Fields(input, path, "type", "points", "amplitude", "frequency",
            "phaseDeg", "offset", "coefficients", "expression");
        switch (KinematicTree.ReadText(fields["type"], path + ".type"))
        {
            case "table":
                fields = KinematicTree.Fields(input, path, "type", "points");
                var points = ReadArray(fields["points"], "points", 2, 4096);
                _points = new (double X, double Y)[points.GetArrayLength()];
                for (int i = 0; i < _points.Length; i++)
                {
                    string name = $"points[{i}]";
                    var point = ReadArray(points[i], name, 2, 2);
                    _points[i] = (ReadNumber(point[0], name + "[0]"), ReadNumber(point[1], name + "[1]"));
                    if (i > 0 && _points[i - 1].X >= _points[i].X)
                        throw Error(name, "expected strictly increasing source coordinates");
                }
                break;
            case "sine":
                fields = KinematicTree.Fields(input, path, "type", "amplitude", "frequency", "phaseDeg", "offset");
                _amplitude = ReadNumber(fields["amplitude"], "amplitude");
                _frequency = ReadNumber(fields["frequency"], "frequency", 1);
                _phase = Math.IEEERemainder(ReadNumber(fields["phaseDeg"], "phaseDeg", 0), 360);
                _offset = ReadNumber(fields["offset"], "offset", 0);
                break;
            case "polynomial":
                fields = KinematicTree.Fields(input, path, "type", "coefficients");
                var coefficients = ReadArray(fields["coefficients"], "coefficients", 1, 4);
                _coefficients = coefficients.EnumerateArray()
                    .Select((value, i) => ReadNumber(value, $"coefficients[{i}]")).ToArray();
                break;
            case "expression":
                fields = KinematicTree.Fields(input, path, "type", "expression");
                if (fields["expression"].ValueKind != JsonValueKind.String)
                    throw Error("expression", "expected a mathematical formula string");
                _expression = new(fields["expression"].GetString()!, path + ".expression");
                break;
            default:
                throw Error("type", "expected table, sine, polynomial or expression");
        }

        Definition = input.Clone();
    }

    internal static KinematicLaw Parse(JsonElement input, string path) => new(input, path);

    internal KinematicExpression.Certificate? ExpressionBounds(double min, double max,
        double lower = double.NegativeInfinity, double upper = double.PositiveInfinity)
    {
        if (_expression == null) return null;
        ValidateInterval(min, max);
        return _expression.Bounds(min, max, lower, upper);
    }

    internal double Evaluate(double x)
    {
        ValidateInterval(x, x);
        return CheckedValue(EvaluateCore(x));
    }

    internal (double Min, double Max) Range(double min, double max)
    {
        ValidateInterval(min, max);
        if (_expression != null)
        {
            var bounds = _expression.Bounds(min, max);
            return (bounds.Min, bounds.Max);
        }
        double start = CheckedValue(EvaluateCore(min)), end = CheckedValue(EvaluateCore(max));
        var range = (Min: Math.Min(start, end), Max: Math.Max(start, end));
        if (min == max)
            return range;

        if (_points.Length > 0)
        {
            foreach (var point in _points)
                if (point.X > min && point.X < max)
                    range = Include(range, point.Y);
        }
        else if (_coefficients.Length > 0)
        {
            foreach (double extremum in PolynomialExtrema())
                if (extremum > min && extremum < max)
                    range = Include(range, EvaluateCore(extremum));
        }
        else if (_amplitude != 0 && _frequency != 0)
        {
            double sweep = Math.Abs(Difference(max, min, 1) * _frequency);
            if (sweep >= 360)
                return (CheckedValue(_offset - Math.Abs(_amplitude)), CheckedValue(_offset + Math.Abs(_amplitude)));

            double first = Angle(_frequency > 0 ? min : max);
            if (ForwardDegrees(first, 90) <= sweep)
                range = Include(range, _offset + _amplitude);
            if (ForwardDegrees(first, -90) <= sweep)
                range = Include(range, _offset - _amplitude);
        }

        return range;
    }

    internal double MaxSlope(double min, double max)
    {
        ValidateInterval(min, max);
        if (_expression != null) return _expression.Bounds(min, max).Slope;
        if (_points.Length > 0)
        {
            double slope = 0;
            for (int i = 1; i < _points.Length; i++)
            {
                var left = _points[i - 1];
                var right = _points[i];
                if (right.X < min || left.X > max)
                    continue;
                double scale = double.IsInfinity(right.X - left.X) || double.IsInfinity(right.Y - left.Y) ? 2 : 1;
                slope = Math.Max(slope, Math.Abs(Difference(right.Y, left.Y, scale) / Difference(right.X, left.X, scale)));
            }
            return CheckedValue(slope);
        }

        if (_coefficients.Length == 0)
        {
            double frequency = Math.Abs(_frequency);
            double amplitude = Math.Abs(_amplitude);
            return CheckedValue((Math.Max(amplitude, frequency) * (Math.PI / 180)) * Math.Min(amplitude, frequency));
        }

        double start = Derivative(min);
        double end = Derivative(max);
        double bound = Math.Max(Math.Abs(start), Math.Abs(end));
        if (_coefficients.Length == 4 && min < max && _coefficients[3] != 0)
        {
            // The middle control point of the quadratic derivative equals the
            // derivative at the midpoint minus its quadratic term across half the width.
            double halfWidth = Difference(max, min, 2);
            double middle = Math.FusedMultiplyAdd(-halfWidth, (3 * _coefficients[3]) * halfWidth,
                Derivative(Blend(min, max, 0.5)));
            bound = Math.Max(bound, Math.Abs(middle));
        }
        return CheckedValue(bound);
    }

    private double EvaluateCore(double x)
    {
        if (_expression != null) return _expression.Evaluate(x);
        if (_points.Length > 0)
        {
            int index = Array.BinarySearch(_points, (x, 0d), BySource);
            if (index >= 0)
                return _points[index].Y;

            index = ~index;
            var left = _points[index - 1];
            var right = _points[index];
            double scale = double.IsInfinity(right.X - left.X) ? 2 : 1;
            return Blend(left.Y, right.Y, Difference(x, left.X, scale) / Difference(right.X, left.X, scale));
        }

        if (_coefficients.Length == 0)
            return _amplitude == 0 ? _offset : Math.FusedMultiplyAdd(_amplitude, double.SinPi(Angle(x) / 180), _offset);

        double value = _coefficients[^1];
        for (int i = _coefficients.Length - 2; i >= 0; i--)
            value = Math.FusedMultiplyAdd(value, x, _coefficients[i]);
        return value;
    }

    private static readonly IComparer<(double X, double Y)> BySource =
        Comparer<(double X, double Y)>.Create((a, b) => a.X.CompareTo(b.X));

    private IEnumerable<double> PolynomialExtrema()
    {
        if (_coefficients.Length < 3)
            yield break;

        double linear = _coefficients[1];
        double quadratic = _coefficients[2];
        double cubic = _coefficients.Length == 4 ? _coefficients[3] : 0;
        double scale = Math.Max(Math.Abs(linear), Math.Max(Math.Abs(quadratic), Math.Abs(cubic)));
        if (scale == 0)
            yield break;

        // A shared binary scale keeps the derivative coefficients and discriminant
        // in range without introducing rounding from division by an arbitrary scale.
        int shift = -Math.ILogB(scale);
        double a = 3 * Math.ScaleB(cubic, shift);
        double b = 2 * Math.ScaleB(quadratic, shift);
        double c = Math.ScaleB(linear, shift);
        if ((a == 0 && cubic != 0) || (b == 0 && quadratic != 0) || (c == 0 && linear != 0))
            throw Error("", "polynomial coefficients exceed the numeric range for extrema");

        if (a == 0)
        {
            if (b != 0)
                yield return CheckedValue(-c / b);
            yield break;
        }

        // Compensate the rounded product in b² - 4ac before taking its square root.
        double fourA = 4 * a;
        double product = fourA * c;
        double discriminant = Math.FusedMultiplyAdd(b, b, -product) - Math.FusedMultiplyAdd(fourA, c, -product);
        if (discriminant < 0)
            yield break;

        if (discriminant == 0)
        {
            yield return CheckedValue((-0.5 * b) / a);
            yield break;
        }

        double q = -0.5 * (b + Math.CopySign(Math.Sqrt(discriminant), b));
        yield return CheckedValue(q / a);
        yield return CheckedValue(c / q);
    }

    private double Derivative(double x)
    {
        if (_expression != null) return _expression.Derivative(x);
        if (IsSine)
            return CheckedValue(Math.CopySign(MaxSlope(x, x), _amplitude) *
                Math.CopySign(1, _frequency) * double.CosPi(Angle(x) / 180));
        double value = 0;
        for (int i = _coefficients.Length - 1; i >= 1; i--)
            value = Math.FusedMultiplyAdd(value, x, i * _coefficients[i]);
        return CheckedValue(value);
    }

    private double Angle(double x)
    {
        double product = CheckedValue(x * _frequency);
        double error = Math.FusedMultiplyAdd(x, _frequency, -product);
        return Math.IEEERemainder(Math.IEEERemainder(product, 360) + Math.IEEERemainder(error, 360) + _phase, 360);
    }

    private static double ForwardDegrees(double start, double end)
    {
        double distance = end - start;
        return distance < 0 ? distance + 360 : distance;
    }

    private static double Difference(double right, double left, double scale)
    {
        double difference = right - left;
        return double.IsFinite(difference) ? difference / scale : right / scale - left / scale;
    }

    private static double Blend(double start, double end, double fraction) =>
        Math.Clamp(Math.FusedMultiplyAdd(start, 1 - fraction, end * fraction), Math.Min(start, end), Math.Max(start, end));

    private (double Min, double Max) Include((double Min, double Max) range, double value) =>
        (Math.Min(range.Min, CheckedValue(value)), Math.Max(range.Max, value));

    private void ValidateInterval(double min, double max)
    {
        if (!double.IsFinite(min) || !double.IsFinite(max) || min > max)
            throw Error("", "expected a finite and ordered source interval");
        if (_points.Length > 0 && (min < _points[0].X || max > _points[^1].X))
            throw Error("", "source interval is outside the table domain");
    }

    private double CheckedValue(double value) => double.IsFinite(value) ? value : throw Error("", "law exceeds the finite numeric range");

    private JsonElement ReadArray(JsonElement value, string name, int min, int max = int.MaxValue)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < min || value.GetArrayLength() > max)
            throw Error(name, $"expected an array with {min} to {max} elements");
        return value;
    }

    private double ReadNumber(JsonElement value, string name, double? defaultValue = null)
    {
        if (value.ValueKind == JsonValueKind.Undefined && defaultValue.HasValue)
            return defaultValue.Value;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && double.IsFinite(number))
            return number;
        throw Error(name, "expected a finite number");
    }

    private McpException Error(string name, string message) =>
        new($"KINEMATIC_DRIVE: {_path}{(name.Length == 0 ? "" : "." + name)}: {message}");
}
