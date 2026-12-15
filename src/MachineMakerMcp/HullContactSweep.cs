using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class HullContact
{
    internal sealed record SweepResult(string Status, double? Fraction);

    internal static SweepResult Sweep(PreparedHull a, PreparedHull b, Vector relativeTravel,
        double toleranceMm, CancellationToken token, ref long remainingWork, double transformError = 0)
    {
        token.ThrowIfCancellationRequested();
        if (!double.IsFinite(toleranceMm) || toleranceMm < 0 || !double.IsFinite(transformError) || transformError < 0)
            throw new InvalidDataException("CH contact tolerance must be finite and nonnegative.");
        long axisCount = a.Normals.Length + b.Normals.Length + (long)a.EdgeDirections.Length * b.EdgeDirections.Length;
        long work = axisCount * (a.Points.Length + b.Points.Length);
        if (work > MaxComparisonWork || work > remainingWork)
            throw new McpException("CH_CONTACT_LIMIT");
        remainingWork -= work;

        var displacement = b.Origin - a.Origin;
        if (!displacement.IsFinite || !relativeTravel.IsFinite)
            return new SweepResult("unresolved", null);

        var absoluteDisplacement = displacement.Abs();
        var absoluteTravel = relativeTravel.Abs();
        var overlap = new SweepInterval(0, 1);
        var within = new SweepInterval(0, 1);
        var possible = new SweepInterval(0, 1);
        bool uncertain = false;
        foreach (var normal in a.Normals) CheckAxis(normal);
        foreach (var normal in b.Normals) CheckAxis(normal);
        foreach (var edgeA in a.EdgeDirections)
        foreach (var edgeB in b.EdgeDirections)
        {
            token.ThrowIfCancellationRequested();
            var cross = edgeA.Cross(edgeB);
            if (cross.MaxComponent != 0) CheckAxis(cross.Unit());
        }
        token.ThrowIfCancellationRequested();

        if (possible.IsEmpty) return new SweepResult("separated", null);
        if (uncertain) return new SweepResult("unresolved", null);
        if (!overlap.IsEmpty) return new SweepResult("overlap", overlap.Midpoint);
        if (!within.IsEmpty) return new SweepResult("within_tolerance", within.Midpoint);
        return new SweepResult("unresolved", null);

        void CheckAxis(Vector axis)
        {
            token.ThrowIfCancellationRequested();
            if (possible.IsEmpty) return;
            var (minA, maxA) = Project(a.Points, axis);
            var (minB, maxB) = Project(b.Points, axis);
            double shift = axis.Dot(displacement);
            double rate = axis.Dot(relativeTravel);
            var errorAxis = axis.Abs() * ProjectionRoundoff;
            double staticRoundoff = errorAxis.Dot(a.Extent) + errorAxis.Dot(b.Extent) + errorAxis.Dot(absoluteDisplacement);
            double roundoff = staticRoundoff + errorAxis.Dot(absoluteTravel) + transformError;
            CheckGap(shift + (minB - maxA), rate);
            CheckGap(-shift + (minA - maxB), -rate);

            void CheckGap(double start, double slope)
            {
                if (!double.IsFinite(start) || !double.IsFinite(slope) || !double.IsFinite(roundoff))
                {
                    uncertain = true;
                    return;
                }

                // Compare snaps projection noise to zero. A stationary sweep has exactly
                // the same classification, including equality at the tolerance boundary.
                double threshold = Math.Max(toleranceMm, staticRoundoff);
                if (relativeTravel.MaxComponent == 0 && transformError == 0)
                {
                    within.Clip(start, 0, threshold);
                    possible.Clip(start, 0, threshold);
                    overlap.Clip(start, 0, Math.BitDecrement(-threshold));
                    return;
                }

                // Bound each affine signed gap independently. Inner intervals supply
                // witnesses and the outer interval proves separation when empty.
                overlap.Clip(start, slope, Math.BitDecrement(-toleranceMm - roundoff), rounding: -1);
                within.Clip(start, slope, toleranceMm - roundoff, rounding: -1);
                possible.Clip(start, slope, toleranceMm + roundoff, rounding: 1);
            }
        }
    }

    private struct SweepInterval(double first, double last)
    {
        private double first = first;
        private double last = last;
        internal readonly bool IsEmpty => first > last;
        internal readonly double Midpoint => first + (last - first) * 0.5;

        internal void Clip(double start, double slope, double limit, int rounding = 0)
        {
            if (IsEmpty) return;
            if (slope == 0)
            {
                if (start > limit) first = double.PositiveInfinity;
                return;
            }

            double root = (limit - start) / slope;
            // An overflowing subtraction may have a finite quotient. Scale the
            // numerator and denominator before division in that case.
            if (double.IsInfinity(root) && double.IsFinite(limit) &&
                double.IsInfinity(limit - start))
                root = (limit * 0.5 - start * 0.5) / (slope * 0.5);

            if (slope > 0)
            {
                if (rounding < 0) root = Math.BitDecrement(root);
                if (rounding > 0) root = Math.BitIncrement(root);
                last = Math.Min(last, root);
            }
            else
            {
                if (rounding < 0) root = Math.BitIncrement(root);
                if (rounding > 0) root = Math.BitDecrement(root);
                first = Math.Max(first, root);
            }
        }
    }
}
