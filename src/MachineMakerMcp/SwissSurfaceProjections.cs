using Bounds = MachineMakerMcp.OsdExchange.SurfaceBounds;

namespace MachineMakerMcp;

// Each OSD vertex already has its file Matrix applied when it reaches these projections.
internal sealed class SwissSurfaceProjections(SwissTools.ContactFrame frame)
{
    internal sealed record Separation(string Status, double? GapMm, double[]? NormalInX1);
    internal SwissTools.ContactFrame Frame => frame;

    // In a head frame the fixed node is X1 itself. The rotating node is B.
    internal Bounds[] Fixed { get; } = [new(frame.First), new(X1ToB(frame.Second))];
    internal Bounds[] Rotating { get; } = [new(frame.Second), new(frame.First)];

    private static double[] X1ToB(double[] b)
    {
        // Invert the rigid node pose [R,t] as [Rᵀ,−Rᵀt], independently of the OSD rotations.
        double[] inverse = new double[16];
        for (int axis = 0; axis < 3; axis++)
        {
            int row = 4 * axis;
            for (int k = 0; k < 3; k++)
            {
                inverse[row + k] = b[4 * k + axis];
                inverse[row + 3] -= b[4 * k + axis] * b[4 * k + 3];
            }
        }
        inverse[15] = 1;
        return inverse;
    }

    internal Separation? Measure(double[]? fixedMatrix, double[]? rotatingMatrix)
    {
        if (fixedMatrix is null || rotatingMatrix is null) return null;
        double scale = 0;
        foreach (var matrix in new[] { fixedMatrix, rotatingMatrix, frame.Second })
            for (int k = 3; k < 12; k += 4)
                scale = Math.Max(scale, Math.Abs(matrix[k]));

        double best = 0;
        double[]? normal = null;
        for (int basis = 0; basis < 2; basis++)
        {
            var a = Fixed[basis].Limits;
            var b = Rotating[basis].Limits;
            if (a is null || b is null) return null;
            var toX1 = basis == 0 ? frame.First : frame.Second;
            for (int axis = 0; axis < 3; axis++)
            {
                scale = Math.Max(scale, Math.Max(Math.Abs(a[0][axis]), Math.Abs(a[1][axis])));
                scale = Math.Max(scale, Math.Max(Math.Abs(b[0][axis]), Math.Abs(b[1][axis])));
                double forward = b[0][axis] - a[1][axis], backward = a[0][axis] - b[1][axis];
                double gap = Math.Max(forward, backward);
                if (gap <= best) continue;
                best = gap;
                // A column of the node rotation gives its unit axis in X1. Point toward B.
                double sign = forward > backward ? 1 : -1;
                normal = [sign * toX1[axis], sign * toX1[axis + 4], sign * toX1[axis + 8]];
            }
        }

        // Guard against cancellation at remote origins as well as tiny gaps near contact.
        double tolerance = Math.Max(1e-8, Math.ScaleB(scale, -46));
        return double.IsFinite(best) && best > tolerance
            ? new("separated", best, normal)
            : new("inconclusive", null, null);
    }
}
