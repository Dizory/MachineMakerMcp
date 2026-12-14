using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class StepTriangle
{
    private const double RelativeAreaTolerance = 1e-12;
    private const double AxisTolerance = 1e-9;

    internal static double[][] Transform(double[][] points, double[] planeOrigin,
        double[] planeZ, double[] planeX, int scale, double[] matrix)
    {
        bool quadrilateral = points.Length == 4;
        var (normal, extent) = quadrilateral ? Measure([points[0], points[1], points[2]]) : Measure(points);
        var z = UnitDirection(planeZ);
        var x = UnitDirection(planeX);
        if (!IsPoint(planeOrigin) || Math.Abs(Dot(z, x)) > AxisTolerance ||
            !FacesDirection(normal, z))
            throw new McpException("STEP_FACET_PLANE");

        // Both diagonal splits must face the declared normal in the loop's order.
        if (quadrilateral)
        {
            foreach (var ids in OtherCorners)
            {
                var (otherNormal, otherExtent) = Measure([points[ids.A], points[ids.B], points[ids.C]]);
                if (!FacesDirection(otherNormal, z)) throw new McpException("STEP_FACET_PLANE");
                extent = Math.Max(extent, otherExtent);
            }
        }

        // Use a 0.1 nm floor in millimeters plus one billionth of the face extent.
        var planeTolerance = 1e-7 / scale + 1e-9 * extent;
        var transformed = new double[points.Length][];
        for (var i = 0; i < points.Length; i++)
        {
            var point = points[i];
            var offset = Difference(point, planeOrigin);
            var distance = Dot(z, offset);
            if (!double.IsFinite(distance) || Math.Abs(distance) > planeTolerance)
                throw new McpException("STEP_FACET_PLANE");

            var px = point[0] * scale;
            var py = point[1] * scale;
            var pz = point[2] * scale;
            transformed[i] =
            [
                matrix[0] * px + matrix[1] * py + matrix[2] * pz + matrix[3],
                matrix[4] * px + matrix[5] * py + matrix[6] * pz + matrix[7],
                matrix[8] * px + matrix[9] * py + matrix[10] * pz + matrix[11]
            ];
        }

        if (quadrilateral)
        {
            // A large translation can change the sign of a corner even when all areas remain nonzero.
            double Rotate(int row) => matrix[row] * z[0] + matrix[row + 1] * z[1] + matrix[row + 2] * z[2];
            double[] placedZ = [Rotate(0), Rotate(4), Rotate(8)];
            void CheckCorner(int a, int b, int c)
            {
                var (placed, _) = Measure([transformed[a], transformed[b], transformed[c]]);
                if (!(Dot(placed, placedZ) > 0)) throw new McpException("STEP_FACET_PLANE");
            }
            CheckCorner(0, 1, 2);
            foreach (var ids in OtherCorners) CheckCorner(ids.A, ids.B, ids.C);
        }
        else
        {
            Measure(transformed);
        }
        return transformed;
    }

    private static readonly (int A, int B, int C)[] OtherCorners = [(0, 2, 3), (0, 1, 3), (1, 2, 3)];

    private static bool FacesDirection(double[] normal, double[] z) =>
        Dot(normal, z) >= (1 - AxisTolerance) * Math.Sqrt(Dot(normal, normal));

    private static (double[] Normal, double Extent) Measure(double[][] points)
    {
        if (points.Length != 3 || !points.All(IsPoint))
            throw new McpException("STEP_FACET_DEGENERATE");

        var ab = Difference(points[1], points[0]);
        var ac = Difference(points[2], points[0]);
        var extent = Math.Max(MaxComponent(ab), MaxComponent(ac));
        if (extent == 0 || !double.IsFinite(extent))
            throw new McpException("STEP_FACET_DEGENERATE");

        Divide(ab, extent);
        Divide(ac, extent);
        double[] normal =
        [
            ab[1] * ac[2] - ab[2] * ac[1],
            ab[2] * ac[0] - ab[0] * ac[2],
            ab[0] * ac[1] - ab[1] * ac[0]
        ];
        if (Dot(normal, normal) <= RelativeAreaTolerance * RelativeAreaTolerance)
            throw new McpException("STEP_FACET_DEGENERATE");

        return (normal, extent);
    }

    private static double[] UnitDirection(double[] direction)
    {
        if (!IsPoint(direction) || MaxComponent(direction) == 0)
            throw new McpException("STEP_FACET_PLANE");

        var unit = (double[])direction.Clone();
        Divide(unit, MaxComponent(unit));
        Divide(unit, Math.Sqrt(Dot(unit, unit)));
        return unit;
    }

    private static bool IsPoint(double[] point) =>
        point.Length == 3 && point.All(double.IsFinite);

    private static double[] Difference(double[] a, double[] b) =>
        [a[0] - b[0], a[1] - b[1], a[2] - b[2]];

    private static double MaxComponent(double[] vector) =>
        Math.Max(Math.Abs(vector[0]), Math.Max(Math.Abs(vector[1]), Math.Abs(vector[2])));

    private static double Dot(double[] a, double[] b) =>
        a[0] * b[0] + a[1] * b[1] + a[2] * b[2];

    private static void Divide(double[] vector, double divisor)
    {
        for (var i = 0; i < vector.Length; i++)
            vector[i] /= divisor;
    }
}
