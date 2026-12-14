using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class StepFacetMetrics
{
    internal sealed record Summary(int[] Path, int DefinitionId, int SolidId, int FaceCount,
        int TriangleCount, double[] MinMm, double[] MaxMm, double SurfaceAreaMm2,
        double? SignedVolumeMm3, int EdgeCount, int BoundaryEdgeCount,
        int InconsistentEdgeCount, int NonManifoldEdgeCount);

    internal static Summary Measure(StepFacets.Part part, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var triangles = part.Triangles;
        if (triangles.Length == 0) throw new McpException("STEP_FACET_RANGE");

        var origin = triangles[0].Points[0];
        var min = (double[])origin.Clone();
        var max = (double[])origin.Clone();
        var faces = new HashSet<int>();
        var edges = new Dictionary<(int Low, int High), (int Count, int Forward)>();
        var area = new CompensatedSum();
        var volume = new CompensatedSum();

        for (int i = 0; i < triangles.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var first = triangles[i];
            MeasureTriangle(first);
            var ids = first.PointIds;
            AddEdge(ids[0], ids[1]);
            AddEdge(ids[1], ids[2]);

            if (i + 1 < triangles.Length && IsQuadSplit(first, triangles[i + 1]))
            {
                var second = triangles[++i];
                MeasureTriangle(second);
                var corners = second.PointIds;
                AddEdge(corners[1], corners[2]);
                AddEdge(corners[2], corners[0]);
            }
            else
            {
                AddEdge(ids[2], ids[0]);
            }
        }

        int boundary = 0;
        int inconsistent = 0;
        int nonManifold = 0;
        foreach (var (count, forward) in edges.Values)
        {
            token.ThrowIfCancellationRequested();
            if (count == 1) boundary++;
            else if (count > 2) nonManifold++;
            else if (forward != 1) inconsistent++;
        }

        double signedVolume = volume.Value;
        return new Summary(part.Path, part.DefinitionId, part.SolidId, faces.Count,
            triangles.Length, min, max, area.Value,
            boundary == 0 && inconsistent == 0 && nonManifold == 0 ? signedVolume : null,
            edges.Count, boundary, inconsistent, nonManifold);

        void MeasureTriangle(StepFacets.Triangle triangle)
        {
            faces.Add(triangle.FaceId);
            foreach (var point in triangle.Points)
            {
                for (int axis = 0; axis < 3; axis++)
                {
                    double coordinate = Finite(point[axis]);
                    min[axis] = Math.Min(min[axis], coordinate);
                    max[axis] = Math.Max(max[axis], coordinate);
                }
            }

            var a = triangle.Points[0];
            var ab = Difference(triangle.Points[1], a);
            var ac = Difference(triangle.Points[2], a);
            var (nx, ny, nz) = (Finite(ab.Y * ac.Z - ab.Z * ac.Y),
                Finite(ab.Z * ac.X - ab.X * ac.Z), Finite(ab.X * ac.Y - ab.Y * ac.X));
            double triangleArea = double.Hypot(double.Hypot(nx * 0.5, ny * 0.5), nz * 0.5);
            // StepTriangle has already rejected degenerate faces in scaled coordinates.
            if (triangleArea == 0) throw new McpException("STEP_FACET_RANGE");
            area.Add(triangleArea);

            // The first vertex of the occurrence is the origin of the tetrahedra.
            var offset = Difference(a, origin);
            volume.Add(offset.X * (nx / 6) + offset.Y * (ny / 6) + offset.Z * (nz / 6));
        }

        void AddEdge(int from, int to)
        {
            bool forward = from < to;
            var key = forward ? (from, to) : (to, from);
            var uses = edges.GetValueOrDefault(key);
            edges[key] = (uses.Count + 1, uses.Forward + (forward ? 1 : 0));
        }
    }

    // Drop the diagonal only from the two triangles emitted for this face.
    private static bool IsQuadSplit(StepFacets.Triangle first, StepFacets.Triangle second) =>
        first.FaceId == second.FaceId &&
        first.PointIds[0] == second.PointIds[0] && first.PointIds[2] == second.PointIds[1];

    private static (double X, double Y, double Z) Difference(double[] a, double[] b) =>
        (Finite(a[0] - b[0]), Finite(a[1] - b[1]), Finite(a[2] - b[2]));

    private static double Finite(double value) =>
        double.IsFinite(value) ? value : throw new McpException("STEP_FACET_RANGE");

    private struct CompensatedSum
    {
        private double sum;
        private double correction;

        internal readonly double Value => Finite(sum + correction);

        internal void Add(double value)
        {
            Finite(value);
            double next = Finite(sum + value);
            double residual = Math.Abs(sum) >= Math.Abs(value)
                ? (sum - next) + value
                : (value - next) + sum;
            correction = Finite(correction + residual);
            sum = next;
        }
    }
}
