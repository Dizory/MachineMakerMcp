using System.Buffers.Binary;
using System.Globalization;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class OsdSurfaceColors
{
    internal const double DefaultToleranceMm = 0.001;
    private const int QueryBudget = 10_000_000;
    private const double ParallelCosine = 1 - 1e-10;

    internal static double[][] Transfer(byte[] source, int start, OsdMesh target, double tolerance,
        CancellationToken token)
    {
        var original = OsdMesh.Decode(source, placed: false, token);
        var colors = ReadColors(source, start, original.Triangles.Length, token);
        var facets = new Facet[original.Triangles.Length];
        for (int i = 0; i < facets.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            facets[i] = MakeFacet(original, i, colors[i]);
        }

        var tree = Build(facets, 0, facets.Length, token);
        double[][] result = new double[target.Triangles.Length][];
        int budget = QueryBudget;
        for (int i = 0; i < result.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Facet facet = MakeFacet(target, i, null);
            // Interior samples avoid interpreting a shared edge as a color region.
            Rgb? color = null;
            foreach (var (a, b) in Samples)
            {
                Point point = facet.A + (facet.B - facet.A) * a + (facet.C - facet.A) * b;
                var match = new Match();
                Find(tree, facets, point, facet.Normal, tolerance, i, ref budget, ref match, token);
                if (match.Color == null || match.Unknown) throw Failure("UNMATCHED", i);
                if (color != null && color != match.Color) throw Failure("AMBIGUOUS", i);
                color = match.Color;
            }
            Rgb rgb = color!.Value;
            CheckPlanarOverlap(tree, facets, facet, rgb, tolerance, i, ref budget, token);
            result[i] = [rgb.R, rgb.G, rgb.B];
        }
        return result;
    }

    private static readonly (double A, double B)[] Samples =
        [(1.0 / 3, 1.0 / 3), (0.1, 0.1), (0.8, 0.1), (0.1, 0.8), (0.45, 0.1), (0.45, 0.45), (0.1, 0.45)];

    private static Rgb?[] ReadColors(byte[] source, int start, int triangleCount, CancellationToken token)
    {
        var colors = new Rgb?[triangleCount];
        int mode = 0, count = 0, triangle = 0;
        Rgb? current = null, first = null, previous = null, penultimate = null;
        for (int offset = start; offset < source.Length; offset = MachineTools.NextRecord(source, offset))
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> payload = source.AsSpan(offset + 1);
            switch (source[offset])
            {
                case 0:
                    mode = BinaryPrimitives.ReadInt32LittleEndian(payload);
                    count = 0;
                    break;
                case 1:
                    mode = 0;
                    break;
                case 4:
                    current = new Rgb(BinaryPrimitives.ReadSingleLittleEndian(payload),
                        BinaryPrimitives.ReadSingleLittleEndian(payload[4..]),
                        BinaryPrimitives.ReadSingleLittleEndian(payload[8..]));
                    break;
                case 3 when mode is >= 4 and <= 6:
                    if (count == 0) first = current;
                    if (count >= 2 && (mode != 4 || count % 3 == 2))
                    {
                        Rgb? other = mode == 6 ? first : penultimate;
                        colors[triangle++] = current == previous && current == other ? current : null;
                    }
                    penultimate = previous;
                    previous = current;
                    count++;
                    break;
            }
        }
        return colors;
    }

    private static McpException Failure(string code, int triangle) =>
        new($"OSD_SURFACE_COLOR_{code} triangleIndex={triangle.ToString(CultureInfo.InvariantCulture)}. Specify triangleColors.");

    private static Node? Build(Facet[] facets, int start, int count, CancellationToken token)
    {
        if (count == 0) return null;
        token.ThrowIfCancellationRequested();
        Bounds bounds = facets[start].Box;
        for (int i = start + 1; i < start + count; i++)
            bounds = bounds.Union(facets[i].Box);
        if (count <= 8) return new Node(bounds, start, count, null, null);

        Point size = bounds.Max - bounds.Min;
        int axis = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
        Array.Sort(facets, start, count, Comparer<Facet>.Create((a, b) =>
            a.Box.Center(axis).CompareTo(b.Box.Center(axis))));
        int half = count / 2;
        return new Node(bounds, 0, 0, Build(facets, start, half, token),
            Build(facets, start + half, count - half, token));
    }

    private static void Find(Node? node, Facet[] facets, Point point, Point targetNormal, double tolerance, int triangle,
        ref int budget, ref Match match, CancellationToken token)
    {
        if (node == null) return;
        SpendQuery(triangle, ref budget, token);
        if (!node.Box.Contains(point, tolerance)) return;
        if (node.Count == 0)
        {
            Find(node.Left, facets, point, targetNormal, tolerance, triangle, ref budget, ref match, token);
            Find(node.Right, facets, point, targetNormal, tolerance, triangle, ref budget, ref match, token);
            return;
        }
        for (int i = node.Start; i < node.Start + node.Count; i++)
        {
            Facet facet = facets[i];
            if (!facet.Box.Contains(point, tolerance) || !facet.IsNear(point, targetNormal, tolerance * tolerance)) continue;
            if (facet.Color == null)
                match.Unknown = true;
            else if (match.Color != null && match.Color != facet.Color)
                throw Failure("AMBIGUOUS", triangle);
            else
                match.Color = facet.Color;
        }
    }

    private static void CheckPlanarOverlap(Node? node, Facet[] facets, Facet target, Rgb color,
        double tolerance, int triangle, ref int budget, CancellationToken token)
    {
        if (node == null) return;
        SpendQuery(triangle, ref budget, token);
        if (!target.Box.Overlaps(node.Box, tolerance)) return;
        if (node.Count == 0)
        {
            CheckPlanarOverlap(node.Left, facets, target, color, tolerance, triangle, ref budget, token);
            CheckPlanarOverlap(node.Right, facets, target, color, tolerance, triangle, ref budget, token);
            return;
        }
        for (int i = node.Start; i < node.Start + node.Count; i++)
        {
            Facet facet = facets[i];
            if (facet.Color == color || !target.Box.Overlaps(facet.Box, tolerance) ||
                !target.HasPlanarInteriorOverlap(facet, tolerance)) continue;
            throw Failure(facet.Color == null ? "UNMATCHED" : "AMBIGUOUS", triangle);
        }
    }

    private static void SpendQuery(int triangle, ref int budget, CancellationToken token)
    {
        if (--budget < 0) throw Failure("SEARCH_LIMIT", triangle);
        if ((budget & 1023) == 0) token.ThrowIfCancellationRequested();
    }

    private static Facet MakeFacet(OsdMesh mesh, int index, Rgb? color)
    {
        int[] triangle = mesh.Triangles[index];
        Point a = Point.Read(mesh.Vertices[triangle[0]]);
        Point b = Point.Read(mesh.Vertices[triangle[1]]);
        Point c = Point.Read(mesh.Vertices[triangle[2]]);
        return new Facet(a, b, c, Point.Cross(b - a, c - a),
            new Bounds(Point.Min(Point.Min(a, b), c), Point.Max(Point.Max(a, b), c)), color);
    }

    private readonly record struct Rgb(float R, float G, float B);
    private struct Match
    {
        public Rgb? Color;
        public bool Unknown;
    }

    private sealed record Node(Bounds Box, int Start, int Count, Node? Left, Node? Right);

    private readonly record struct Facet(Point A, Point B, Point C, Point Normal, Bounds Box, Rgb? Color)
    {
        public bool IsNear(Point point, Point targetNormal, double toleranceSquared)
        {
            double lengthSquared = Normal.Dot(Normal);
            if (lengthSquared <= 0) return false;
            double height = (point - A).Dot(Normal);
            if (height * height > toleranceSquared * lengthSquared) return false;
            if (Point.Cross(B - A, point - A).Dot(Normal) >= 0 &&
                Point.Cross(C - B, point - B).Dot(Normal) >= 0 &&
                Point.Cross(A - C, point - C).Dot(Normal) >= 0) return true;
            // For parallel facets require a projection onto the triangle itself to avoid color bleed across shared edges.
            double normalDot = Normal.Dot(targetNormal);
            if (normalDot * normalDot >= ParallelCosine * ParallelCosine *
                lengthSquared * targetNormal.Dot(targetNormal)) return false;
            return SegmentDistanceSquared(point, A, B) <= toleranceSquared ||
                SegmentDistanceSquared(point, B, C) <= toleranceSquared ||
                SegmentDistanceSquared(point, C, A) <= toleranceSquared;
        }

        public bool HasPlanarInteriorOverlap(Facet source, double tolerance)
        {
            double length = Math.Sqrt(Normal.Dot(Normal));
            double sourceLength = Math.Sqrt(source.Normal.Dot(source.Normal));
            if (length == 0 || sourceLength == 0) return false;
            Point unit = Normal * (1 / length);
            // Treat parallel facets in the tolerance slab as candidates irrespective of winding.
            if (Math.Abs(source.Normal.Dot(unit)) < ParallelCosine * sourceLength) return false;
            Point a = source.A - A;
            Point b = source.B - A;
            Point c = source.C - A;
            if (Math.Abs(a.Dot(unit)) > tolerance || Math.Abs(b.Dot(unit)) > tolerance ||
                Math.Abs(c.Dot(unit)) > tolerance) return false;

            // Clip the projected source triangle against the three directed edges of the target.
            Span<Point> polygon = stackalloc Point[6];
            Span<Point> clipped = stackalloc Point[6];
            polygon[0] = a - unit * a.Dot(unit);
            polygon[1] = b - unit * b.Dot(unit);
            polygon[2] = c - unit * c.Dot(unit);
            Point u = B - A;
            Point v = C - A;
            int count = Clip(polygon[..3], clipped, default, u, unit);
            count = Clip(clipped[..count], polygon, u, v, unit);
            count = Clip(polygon[..count], clipped, v, default, unit);
            double twiceArea = 0;
            for (int i = 1; i + 1 < count; i++)
                twiceArea += Point.Cross(clipped[i] - clipped[0], clipped[i + 1] - clipped[0]).Dot(unit);
            // A shared edge or point has zero area. Allow rounding noise relative to the target area.
            return Math.Abs(twiceArea) > length * 1e-12;
        }

        private static int Clip(ReadOnlySpan<Point> input, Span<Point> output, Point start, Point end, Point normal)
        {
            if (input.IsEmpty) return 0;
            Point inward = Point.Cross(normal, end - start);
            Point previous = input[^1];
            double previousSide = (previous - start).Dot(inward);
            int count = 0;
            foreach (Point point in input)
            {
                double side = (point - start).Dot(inward);
                if ((previousSide < 0 && side > 0) || (previousSide > 0 && side < 0))
                    output[count++] = previous + (point - previous) * (previousSide / (previousSide - side));
                if (side >= 0) output[count++] = point;
                previous = point;
                previousSide = side;
            }
            return count;
        }

        private static double SegmentDistanceSquared(Point point, Point start, Point end)
        {
            Point edge = end - start;
            Point delta = point - start;
            Point distance = delta - edge * Math.Clamp(delta.Dot(edge) / edge.Dot(edge), 0, 1);
            return distance.Dot(distance);
        }
    }

    private readonly record struct Bounds(Point Min, Point Max)
    {
        public Bounds Union(Bounds other) => new(Point.Min(Min, other.Min), Point.Max(Max, other.Max));

        public double Center(int axis) => Min.At(axis) + Max.At(axis);

        public bool Overlaps(Bounds other, double t) =>
            Min.X <= other.Max.X + t && Max.X >= other.Min.X - t &&
            Min.Y <= other.Max.Y + t && Max.Y >= other.Min.Y - t &&
            Min.Z <= other.Max.Z + t && Max.Z >= other.Min.Z - t;

        public bool Contains(Point p, double t) =>
            p.X >= Min.X - t && p.X <= Max.X + t && p.Y >= Min.Y - t && p.Y <= Max.Y + t &&
            p.Z >= Min.Z - t && p.Z <= Max.Z + t;
    }

    private readonly record struct Point(double X, double Y, double Z)
    {
        public static Point Read(double[] p) => new(p[0], p[1], p[2]);
        public double At(int axis) => axis == 0 ? X : axis == 1 ? Y : Z;
        public double Dot(Point b) => X * b.X + Y * b.Y + Z * b.Z;
        public static Point Cross(Point a, Point b) =>
            new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        public static Point Min(Point a, Point b) =>
            new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
        public static Point Max(Point a, Point b) =>
            new(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));
        public static Point operator +(Point a, Point b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Point operator -(Point a, Point b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Point operator *(Point a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    }
}
