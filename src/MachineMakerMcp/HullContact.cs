using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class HullContact
{
    private const int MaxVertices = 4096;
    private const int MaxTriangles = 8192;
    private const long MaxValidationWork = 10_000_000;
    private const long MaxComparisonWork = 20_000_000;
    private const double GeometryEpsilon = 1e-12;
    private const double ProjectionRoundoff = 8 * 2.220446049250313e-16;

    internal sealed record Hull(double[][] Vertices, int[][] Triangles);
    internal sealed record Result(string Status, double ProjectionMm);
    internal sealed record PreparedHull(
        Vector Origin, Vector Extent, Vector[] Points, Vector[] Normals, Vector[] EdgeDirections);

    internal static PreparedHull Prepare(Hull hull, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int vertexCount = hull.Vertices.Length;
        int triangleCount = hull.Triangles.Length;
        if (vertexCount > MaxVertices || triangleCount > MaxTriangles ||
            (long)vertexCount * triangleCount > MaxValidationWork)
            throw new McpException("CH_CONTACT_LIMIT");
        if (vertexCount < 4 || triangleCount < 4)
            throw new InvalidDataException("CH contact requires a closed three-dimensional hull.");

        var usedVertices = new bool[vertexCount];
        foreach (var triangle in hull.Triangles)
        {
            token.ThrowIfCancellationRequested();
            if (triangle is not { Length: 3 } || (uint)triangle[0] >= vertexCount ||
                (uint)triangle[1] >= vertexCount || (uint)triangle[2] >= vertexCount)
                throw new InvalidDataException("CH hull contains an invalid triangle.");
            usedVertices[triangle[0]] = usedVertices[triangle[1]] = usedVertices[triangle[2]] = true;
        }
        int surfaceVertices = usedVertices.Count(used => used);
        if (surfaceVertices < 4)
            throw new InvalidDataException("CH contact requires a closed three-dimensional hull.");

        var origin = ReadPoint(hull.Vertices[Array.IndexOf(usedVertices, true)]);
        var extent = default(Vector);
        var normalized = new Vector[vertexCount];
        var surfacePoints = new Vector[surfaceVertices];
        int surfaceIndex = 0;
        var distinctPoints = new HashSet<Vector>();
        for (int i = 0; i < vertexCount; i++)
        {
            token.ThrowIfCancellationRequested();
            var point = ReadPoint(hull.Vertices[i]);
            if (!distinctPoints.Add(point))
                throw new InvalidDataException("CH hull contains duplicate vertices.");
            var offset = point - origin;
            if (!offset.IsFinite)
                throw new InvalidDataException("CH hull exceeds the coordinate range for contact analysis.");
            normalized[i] = offset;
            if (usedVertices[i])
            {
                surfacePoints[surfaceIndex++] = offset;
                extent = extent.Max(offset.Abs());
            }
        }

        // Work in local, scale-normalized coordinates for the geometric validation.
        double scale = extent.MaxComponent;
        var centroid = default(Vector);
        for (int i = 0; i < vertexCount; i++)
        {
            normalized[i] /= scale;
            if (usedVertices[i])
                centroid += normalized[i];
            else if (!normalized[i].IsFinite || normalized[i].MaxComponent > 1 + GeometryEpsilon)
                throw new InvalidDataException("CH hull contains an unreferenced vertex outside its surface.");
        }
        centroid /= surfaceVertices;

        var edges = new Dictionary<(int, int), Edge>();
        var normals = new HashSet<Vector>();
        var components = Enumerable.Range(0, triangleCount).ToArray();
        int componentCount = triangleCount;
        int openEdges = 0;
        int winding = 0;
        for (int i = 0; i < triangleCount; i++)
        {
            token.ThrowIfCancellationRequested();
            var triangle = hull.Triangles[i];
            int a = triangle[0], b = triangle[1], c = triangle[2];
            var ab = normalized[b] - normalized[a];
            var ac = normalized[c] - normalized[a];
            if (ab.MaxComponent == 0 || ac.MaxComponent == 0)
                throw new InvalidDataException("CH hull contains a degenerate triangle.");
            var cross = ab.Unit().Cross(ac.Unit());
            if (cross.MaxComponent <= GeometryEpsilon)
                throw new InvalidDataException("CH hull contains a degenerate triangle.");

            var normal = cross.Unit();
            double interior = normal.Dot(centroid - normalized[a]);
            if (Math.Abs(interior) <= GeometryEpsilon)
                throw new InvalidDataException("CH hull has no resolvable interior volume.");
            int side = Math.Sign(interior);
            if (winding != 0 && winding != side)
                throw new InvalidDataException("CH hull has inconsistent triangle winding or is nonconvex.");
            winding = side;
            foreach (var point in normalized)
            {
                if (-side * normal.Dot(point - normalized[a]) > GeometryEpsilon)
                    throw new InvalidDataException("CH hull contains a face that does not bound a convex solid.");
            }

            normals.Add(normal.Canonical());
            AddEdge(a, b, i);
            AddEdge(b, c, i);
            AddEdge(c, a, i);
        }

        // CHMaker may leave an unreferenced point inside the hull. Every point was
        // checked against every supporting plane, but only indexed points form the surface.
        if (openEdges != 0 || componentCount != 1 || surfaceVertices - edges.Count + triangleCount != 2)
            throw new InvalidDataException("CH hull is not a single closed triangular surface.");

        var directions = new HashSet<Vector>();
        foreach (var (a, b) in edges.Keys)
            directions.Add((normalized[b] - normalized[a]).Unit().Canonical());
        token.ThrowIfCancellationRequested();
        return new PreparedHull(origin, extent, surfacePoints, normals.ToArray(), directions.ToArray());

        void AddEdge(int from, int to, int face)
        {
            var key = (Math.Min(from, to), Math.Max(from, to));
            if (!edges.TryGetValue(key, out var first))
            {
                edges.Add(key, new Edge(from, face, Closed: false));
                openEdges++;
                return;
            }
            if (first.Closed || first.From == from)
                throw new InvalidDataException("CH hull edges must have two oppositely directed faces.");

            edges[key] = first with { Closed = true };
            openEdges--;
            int root = FindComponent(face);
            int otherRoot = FindComponent(first.Face);
            if (root != otherRoot)
            {
                components[root] = otherRoot;
                componentCount--;
            }
        }

        int FindComponent(int face)
        {
            while (components[face] != face)
            {
                components[face] = components[components[face]];
                face = components[face];
            }
            return face;
        }
    }

    internal static Result Compare(Hull a, Hull b, double toleranceMm, CancellationToken token) =>
        Compare(Prepare(a, token), Prepare(b, token), toleranceMm, token);

    internal static Result Compare(PreparedHull a, PreparedHull b, double toleranceMm, CancellationToken token)
    {
        long remainingWork = MaxComparisonWork;
        return Compare(a, b, toleranceMm, token, ref remainingWork);
    }

    internal static Result Compare(PreparedHull a, PreparedHull b, double toleranceMm, CancellationToken token,
        ref long remainingWork)
    {
        token.ThrowIfCancellationRequested();
        if (!double.IsFinite(toleranceMm) || toleranceMm < 0)
            throw new InvalidDataException("CH contact tolerance must be finite and nonnegative.");
        long axisCount = a.Normals.Length + b.Normals.Length + (long)a.EdgeDirections.Length * b.EdgeDirections.Length;
        long work = axisCount * (a.Points.Length + b.Points.Length);
        if (work > MaxComparisonWork || work > remainingWork)
            throw new McpException("CH_CONTACT_LIMIT");
        remainingWork -= work;

        var displacement = b.Origin - a.Origin;
        if (!displacement.IsFinite)
            throw new InvalidDataException("CH hull displacement exceeds the coordinate range for contact analysis.");
        var absoluteDisplacement = displacement.Abs();
        double projection = double.NegativeInfinity;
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

        string status = projection > toleranceMm ? "separated" :
            projection < -toleranceMm ? "overlap" : "within_tolerance";
        return new Result(status, projection);

        void CheckAxis(Vector axis)
        {
            token.ThrowIfCancellationRequested();
            var (minA, maxA) = Project(a.Points, axis);
            var (minB, maxB) = Project(b.Points, axis);
            double shift = axis.Dot(displacement);
            // Using both signed gaps also gives the distance to move intervals out of containment.
            double gap = Math.Max(shift + (minB - maxA), -shift + (minA - maxB));
            if (!double.IsFinite(gap))
                throw new InvalidDataException("CH hull projections exceed the coordinate range for contact analysis.");

            var errorAxis = axis.Abs() * ProjectionRoundoff;
            double roundoff = errorAxis.Dot(a.Extent) + errorAxis.Dot(b.Extent) + errorAxis.Dot(absoluteDisplacement);
            projection = Math.Max(projection, Math.Abs(gap) <= roundoff ? 0 : gap);
        }
    }

    private static Vector ReadPoint(double[] point)
    {
        if (point is not { Length: 3 } || !double.IsFinite(point[0]) ||
            !double.IsFinite(point[1]) || !double.IsFinite(point[2]))
            throw new InvalidDataException("CH hull vertices must have three finite coordinates.");
        return new Vector(point[0], point[1], point[2]);
    }

    private static (double Min, double Max) Project(Vector[] points, Vector axis)
    {
        double min = 0, max = 0; // The first point is the local origin.
        foreach (var point in points)
        {
            double projection = axis.Dot(point);
            min = Math.Min(min, projection);
            max = Math.Max(max, projection);
        }
        return (min, max);
    }

    private readonly record struct Edge(int From, int Face, bool Closed);

    internal readonly record struct Vector(double X, double Y, double Z)
    {
        internal bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);
        internal double MaxComponent => Math.Max(Math.Abs(X), Math.Max(Math.Abs(Y), Math.Abs(Z)));
        internal Vector Abs() => new(Math.Abs(X), Math.Abs(Y), Math.Abs(Z));
        internal Vector Max(Vector other) => new(Math.Max(X, other.X), Math.Max(Y, other.Y), Math.Max(Z, other.Z));
        internal Vector Canonical() => (X != 0 ? X : Y != 0 ? Y : Z) < 0 ? this * -1 : this;

        internal Vector Unit()
        {
            var scaled = this / MaxComponent;
            return scaled / Math.Sqrt(scaled.Dot(scaled));
        }

        internal double Dot(Vector other) => Math.FusedMultiplyAdd(X, other.X, Math.FusedMultiplyAdd(Y, other.Y, Z * other.Z));
        internal Vector Cross(Vector other) => new(
            DifferenceOfProducts(Y, other.Z, Z, other.Y),
            DifferenceOfProducts(Z, other.X, X, other.Z),
            DifferenceOfProducts(X, other.Y, Y, other.X));

        // Retain the rounding residual of the second product when edges are almost parallel.
        private static double DifferenceOfProducts(double a, double b, double c, double d)
        {
            double product = c * d;
            return Math.FusedMultiplyAdd(a, b, -product) + Math.FusedMultiplyAdd(-c, d, product);
        }

        public static Vector operator +(Vector a, Vector b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Vector operator -(Vector a, Vector b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vector operator *(Vector a, double b) => new(a.X * b, a.Y * b, a.Z * b);
        public static Vector operator /(Vector a, double b) => new(a.X / b, a.Y / b, a.Z / b);
    }
}
