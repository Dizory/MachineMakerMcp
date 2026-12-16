using System.Buffers.Binary;
using System.Globalization;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class OsdSurfaceColors
{
    internal const double DefaultToleranceMm = 0.001;
    private const int QueryBudget = 10_000_000;
    private const int CellLimit = 2048;
    private const int CellVertexLimit = 256;
    // In barycentric coordinates the target's signed double area is exactly one.
    private const double AreaEpsilon = 1e-12;
    private static readonly Uv[] Target = [new(0, 0), new(1, 0), new(0, 1)];

    internal static (OsdMesh Mesh, double[][] Colors) Transfer(byte[] source, int start, OsdMesh target,
        double tolerance, CancellationToken token, IReadOnlyDictionary<int, double[]>? overrides = null, OsdMesh? original = null)
    {
        original ??= OsdMesh.Decode(source, placed: false, token);
        var styles = ReadColors(source, start, original.Triangles.Length, token);
        var facets = new Facet[original.Triangles.Length];
        for (int i = 0; i < facets.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            facets[i] = MakeFacet(original, i, styles[i]);
        }

        Node? tree = Build(facets, 0, facets.Length, token);
        var vertices = new List<double[]>(target.Vertices);
        var triangles = new List<int[]>(target.Triangles.Length);
        var resultColors = new List<double[]>(target.Triangles.Length);
        int budget = QueryBudget;
        for (int i = 0; i < target.Triangles.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (overrides != null && overrides.TryGetValue(i, out double[]? manual))
            {
                AddTriangle(triangles, resultColors, target.Triangles[i],
                    new Rgb((float)manual[0], (float)manual[1], (float)manual[2]), i);
                continue;
            }

            Facet facet = MakeFacet(target, i, default);
            var projection = new Projection(facet);
            if (!(projection.NormalLength > 0) || !double.IsFinite(projection.NormalLength))
                throw Failure("PRECISION", i);

            var cells = new List<Cell> { new(Target, null) };
            Cover(tree, facets, facet.Box, projection, tolerance, cells, i, ref budget, token);
            double missingArea = cells.Where(cell => cell.Color == null).Sum(cell => Area(cell.Polygon));
            if (missingArea > AreaEpsilon) throw Failure("UNMATCHED", i);

            Rgb? color = cells.FirstOrDefault(cell => cell.Color != null).Color;
            if (color == null) throw Failure("UNMATCHED", i);
            if (cells.All(cell => cell.Color == null || cell.Color == color))
            {
                AddTriangle(triangles, resultColors, target.Triangles[i], color.Value, i);
                continue;
            }

            var indices = new Dictionary<Uv, int>
            {
                [Target[0]] = target.Triangles[i][0],
                [Target[1]] = target.Triangles[i][1],
                [Target[2]] = target.Triangles[i][2]
            };
            double emittedArea = 0;
            foreach (Cell cell in cells)
            {
                if (cell.Color is not Rgb rgb) continue;
                Uv[] polygon = cell.Polygon;
                for (int corner = 1; corner + 1 < polygon.Length; corner++)
                {
                    double area = Uv.Cross(polygon[corner] - polygon[0], polygon[corner + 1] - polygon[0]);
                    if (area <= AreaEpsilon) continue;
                    emittedArea += area;
                    int a = Vertex(polygon[0]), b = Vertex(polygon[corner]), c = Vertex(polygon[corner + 1]);
                    Point roundedA = Point.ReadFloat(vertices[a]);
                    Point roundedB = Point.ReadFloat(vertices[b]);
                    Point roundedC = Point.ReadFloat(vertices[c]);
                    if (!(Point.Cross(roundedB - roundedA, roundedC - roundedA).Dot(facet.Normal) > 0))
                        throw Failure("PRECISION", i);
                    AddTriangle(triangles, resultColors, [a, b, c], rgb, i);
                }
            }

            if (Math.Abs(emittedArea - 1) > 10 * AreaEpsilon) throw Failure("PRECISION", i);

            int Vertex(Uv uv)
            {
                if (indices.TryGetValue(uv, out int index)) return index;
                index = vertices.Count;
                if (index >= 3 * OsdMesh.Limit) throw Failure("SEARCH_LIMIT", i);
                Point position = projection.Lift(uv);
                vertices.Add([position.X, position.Y, position.Z]);
                indices.Add(uv, index);
                return index;
            }
        }
        return (new OsdMesh([.. vertices], [.. triangles]), [.. resultColors]);
    }

    private static void AddTriangle(List<int[]> triangles, List<double[]> colors, int[] triangle, Rgb color, int index)
    {
        if (triangles.Count >= OsdMesh.Limit) throw Failure("SEARCH_LIMIT", index);
        triangles.Add(triangle);
        colors.Add([color.R, color.G, color.B]);
    }

    private static FaceStyle[] ReadColors(byte[] source, int start, int triangleCount, CancellationToken token)
    {
        var colors = new FaceStyle[triangleCount];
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
                        colors[triangle++] = current == null || previous == null || other == null
                            ? default
                            : current == previous && current == other
                                ? new FaceStyle(current, false)
                                : new FaceStyle(null, true);
                    }
                    penultimate = previous;
                    previous = current;
                    count++;
                    break;
            }
        }
        return colors;
    }

    internal static McpException Failure(string code, int triangle) =>
        new($"OSD_SURFACE_COLOR_{code} triangleIndex={triangle.ToString(CultureInfo.InvariantCulture)}. Specify colorOverrides for this triangle or triangleColors for the whole mesh.");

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

    private static void Cover(Node? node, Facet[] facets, Bounds target, Projection projection, double tolerance,
        List<Cell> cells, int triangle, ref int budget, CancellationToken token)
    {
        if (node == null) return;
        SpendQuery(triangle, ref budget, token);
        if (!node.Box.Overlaps(target, tolerance)) return;
        if (node.Count == 0)
        {
            Cover(node.Left, facets, target, projection, tolerance, cells, triangle, ref budget, token);
            Cover(node.Right, facets, target, projection, tolerance, cells, triangle, ref budget, token);
            return;
        }
        for (int i = node.Start; i < node.Start + node.Count; i++)
        {
            Facet facet = facets[i];
            if (!facet.Box.Overlaps(target, tolerance)) continue;
            Uv[] footprint = projection.Footprint(facet, tolerance);
            if (Area(footprint) <= AreaEpsilon) continue;
            Overlay(footprint, facet.Style, cells, triangle, ref budget, token);
        }
    }

    private static void Overlay(Uv[] footprint, FaceStyle style, List<Cell> cells,
        int triangle, ref int budget, CancellationToken token)
    {
        var color = style.Color;
        int initialCount = cells.Count;
        for (int i = initialCount - 1; i >= 0; i--)
        {
            SpendQuery(triangle, ref budget, token);
            Cell cell = cells[i];
            if (color != null && cell.Color == color) continue;
            Uv[] inside = cell.Polygon;
            var outside = new List<Uv[]>(footprint.Length);
            for (int edge = 0; edge < footprint.Length && inside.Length >= 3; edge++)
            {
                Uv origin = footprint[edge];
                Uv direction = footprint[(edge + 1) % footprint.Length] - origin;
                if (direction == default) continue;
                Uv[] remainder = Clip(inside, p => -Uv.Cross(direction, p - origin));
                inside = Clip(inside, p => Uv.Cross(direction, p - origin));
                if (Area(remainder) > 0) outside.Add(remainder);
            }

            if (Area(inside) <= AreaEpsilon) continue;
            if (style.Gradient) throw Failure("AMBIGUOUS", triangle);
            if (color == null) throw Failure("UNMATCHED", triangle);
            if (cell.Color != null) throw Failure("AMBIGUOUS", triangle);
            if (cells.Count + outside.Count > CellLimit || inside.Length > CellVertexLimit ||
                outside.Any(polygon => polygon.Length > CellVertexLimit))
                throw Failure("SEARCH_LIMIT", triangle);
            cells[i] = new Cell(inside, color);
            foreach (Uv[] remainder in outside) cells.Add(new Cell(remainder, null));
        }
    }

    private static T[] Clip<T>(T[] input, Func<T, double> sideOf, Func<T, T, double, T> interpolate)
    {
        if (input.Length == 0) return input;
        var output = new List<T>(input.Length + 1);
        T previous = input[^1];
        double previousSide = sideOf(previous);
        foreach (T point in input)
        {
            double side = sideOf(point);
            if ((previousSide < 0 && side > 0) || (previousSide > 0 && side < 0))
                output.Add(interpolate(previous, point, previousSide / (previousSide - side)));
            if (side >= 0) output.Add(point);
            previous = point;
            previousSide = side;
        }
        return [.. output];
    }

    private static Uv[] Clip(Uv[] input, Func<Uv, double> sideOf) =>
        Clip(input, sideOf, static (a, b, t) => a + (b - a) * t);

    private static double Area(Uv[] polygon)
    {
        double area = 0;
        for (int i = 1; i + 1 < polygon.Length; i++)
            area += Uv.Cross(polygon[i] - polygon[0], polygon[i + 1] - polygon[0]);
        return area;
    }

    private static void SpendQuery(int triangle, ref int budget, CancellationToken token)
    {
        if (--budget < 0) throw Failure("SEARCH_LIMIT", triangle);
        if ((budget & 1023) == 0) token.ThrowIfCancellationRequested();
    }

    private static Facet MakeFacet(OsdMesh mesh, int index, FaceStyle style)
    {
        int[] triangle = mesh.Triangles[index];
        Point a = Point.Read(mesh.Vertices[triangle[0]]);
        Point b = Point.Read(mesh.Vertices[triangle[1]]);
        Point c = Point.Read(mesh.Vertices[triangle[2]]);
        return new Facet(a, b, c, Point.Cross(b - a, c - a),
            new Bounds(Point.Min(Point.Min(a, b), c), Point.Max(Point.Max(a, b), c)), style);
    }

    private readonly record struct Rgb(float R, float G, float B);
    private readonly record struct FaceStyle(Rgb? Color, bool Gradient);
    private readonly record struct Cell(Uv[] Polygon, Rgb? Color);
    private sealed record Node(Bounds Box, int Start, int Count, Node? Left, Node? Right);
    private readonly record struct Facet(Point A, Point B, Point C, Point Normal, Bounds Box, FaceStyle Style);

    private readonly struct Projection
    {
        private readonly Point origin, u, v, unit;

        public Projection(Facet facet)
        {
            origin = facet.A;
            u = facet.B - origin;
            v = facet.C - origin;
            NormalLength = Math.Sqrt(facet.Normal.Dot(facet.Normal));
            unit = facet.Normal * (1 / NormalLength);
        }

        public double NormalLength { get; }

        public Uv[] Footprint(Facet source, double tolerance)
        {
            Point unitCopy = unit;
            Point[] slab = [source.A - origin, source.B - origin, source.C - origin];
            slab = Clip(slab, p => tolerance - p.Dot(unitCopy),
                static (a, b, t) => a + (b - a) * t);
            slab = Clip(slab, p => tolerance + p.Dot(unitCopy),
                static (a, b, t) => a + (b - a) * t);
            var projected = new Uv[slab.Length];
            for (int i = 0; i < slab.Length; i++)
            {
                Point p = slab[i];
                projected[i] = new Uv(Point.Cross(p, v).Dot(unit) / NormalLength,
                    Point.Cross(u, p).Dot(unit) / NormalLength);
            }

            if (Area(projected) < 0) Array.Reverse(projected);
            projected = Clip(projected, static p => p.X);
            projected = Clip(projected, static p => p.Y);
            return Clip(projected, static p => 1 - p.X - p.Y);
        }

        public Point Lift(Uv point) => origin + u * point.X + v * point.Y;
    }

    private readonly record struct Uv(double X, double Y)
    {
        public static double Cross(Uv a, Uv b) => a.X * b.Y - a.Y * b.X;
        public static Uv operator +(Uv a, Uv b) => new(a.X + b.X, a.Y + b.Y);
        public static Uv operator -(Uv a, Uv b) => new(a.X - b.X, a.Y - b.Y);
        public static Uv operator *(Uv a, double s) => new(a.X * s, a.Y * s);
    }

    private readonly record struct Bounds(Point Min, Point Max)
    {
        public Bounds Union(Bounds other) => new(Point.Min(Min, other.Min), Point.Max(Max, other.Max));

        public double Center(int axis) => Min.At(axis) + Max.At(axis);

        public bool Overlaps(Bounds other, double t) =>
            Min.X <= other.Max.X + t && Max.X >= other.Min.X - t &&
            Min.Y <= other.Max.Y + t && Max.Y >= other.Min.Y - t &&
            Min.Z <= other.Max.Z + t && Max.Z >= other.Min.Z - t;

    }

    private readonly record struct Point(double X, double Y, double Z)
    {
        public static Point Read(double[] p) => new(p[0], p[1], p[2]);
        public static Point ReadFloat(double[] p) => new((float)p[0], (float)p[1], (float)p[2]);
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
