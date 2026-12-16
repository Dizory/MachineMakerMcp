using System.Numerics;
using Exact = MachineMakerMcp.KinematicExpression.Exact;

namespace MachineMakerMcp;

internal static partial class KinematicDriveExport
{
    private static bool TryNativeExpression(KinematicDrive drive, KinematicNode root, KinematicNode source,
        out KinematicHarmonic[] harmonics, out double linearScale)
    {
        harmonics = [];
        linearScale = 0;
        if (drive.Previous is { Nonlinear: true } || drive.Law?.Expression is not { } expression ||
            !expression.TryNativeForm(out var affine, out var terms))
            return false;

        var upstream = Exact.FromDouble(drive.Previous?.RootRatio ?? 1);
        var sourceDesign = Exact.FromDouble(source.Design);
        var linear = affine * upstream;
        if (!linear.TryNativeScale(out linearScale) ||
            !double.IsFinite(linearScale * root.Min) || !double.IsFinite(linearScale * root.Max))
            return false;

        var grouped = new Dictionary<double, (Exact Sine, Exact Cosine)>();
        foreach (var term in terms)
        {
            var frequency = term.PiSlope * upstream * Exact.FromDouble(180);
            if (frequency.IsZero) continue;
            var phase = (term.PiSlope * sourceDesign + term.PhaseInPi) * Exact.FromDouble(2);
            // At the design pose quarter-turn phases exchange or negate the
            // coefficients exactly. Other phases would require rounded arm lengths.
            if (phase.Denominator != BigInteger.One ||
                !frequency.TryNativeScale(out double degrees) ||
                !(frequency * Exact.FromDouble(2)).TryNativeScale(out _))
                return false;
            int quarter = (int)(phase.Numerator % 4);
            quarter = (quarter + (term.Sine ? 4 : 5)) % 4;
            var amplitude = quarter >= 2 ? -term.Amplitude : term.Amplitude;
            double key = Math.Abs(degrees);
            var (sine, cosine) = grouped.GetValueOrDefault(key);
            grouped[key] = (quarter % 2 == 0 ? sine + (degrees < 0 ? -amplitude : amplitude) : sine,
                quarter % 2 == 1 ? cosine + amplitude : cosine);
        }

        var reduced = new List<KinematicHarmonic>();
        double signal = Math.Abs(linearScale) * (root.Max - root.Min);
        foreach (var (frequency, (sine, cosine)) in grouped.OrderBy(item => item.Key))
        {
            if (!(sine * Exact.FromDouble(0.5)).TryNativeScale(out double halfSine) ||
                !(cosine * Exact.FromDouble(0.5)).TryNativeScale(out double halfCosine) ||
                !float.IsFinite((float)(2 * halfCosine)))
                return false;
            if (halfSine == 0 && halfCosine == 0) continue;
            reduced.Add(new(frequency, 2 * halfSine, 2 * halfCosine));
            double phaseTravel = frequency * (root.Max - root.Min) * (Math.PI / 180);
            signal = Math.Max(signal, Math.Max(Math.Abs(2 * halfSine), Math.Abs(2 * halfCosine)) *
                Math.Min(1, phaseTravel * phaseTravel));
        }

        // Cancellation in point evaluation can erase intended motion even
        // when all static XML coefficients are exactly representable.
        double rounding = drive.ApproximationBounds(root.Min, root.Max).Rounding;
        if (signal == 0 ? rounding != 0 : !(2 * rounding <= signal * 1e-8))
            return false;
        harmonics = reduced.ToArray();
        return true;
    }
}
