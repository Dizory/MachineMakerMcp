using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace MachineMakerMcp;

internal static partial class KinematicReport
{
    private sealed record LineView(bool HiddenLines = false, double? SectionMm = null, bool Cutaway = false);
    private readonly record struct DrawingPoint(double X, double Y, double Depth)
    {
        public static DrawingPoint operator -(DrawingPoint a, DrawingPoint b) =>
            new(a.X - b.X, a.Y - b.Y, a.Depth - b.Depth);

        internal DrawingPoint Along(DrawingPoint b, double t) =>
            new(X + (b.X - X) * t, Y + (b.Y - Y) * t, Depth + (b.Depth - Depth) * t);
    }

    private readonly record struct DrawingEdge(DrawingPoint A, DrawingPoint B)
    {
        internal static DrawingEdge Of(DrawingPoint a, DrawingPoint b) =>
            Comparer<(double, double, double)>.Default.Compare((a.X, a.Y, a.Depth), (b.X, b.Y, b.Depth)) <= 0
                ? new(a, b) : new(b, a);
    }

    private readonly record struct DrawingFace(DrawingPoint A, DrawingPoint B, DrawingPoint C, DrawingPoint Normal)
    {
        internal double Area => Normal.Depth;
    }

    private static XElement DrawMeshLines(View view, IEnumerable<OsdMesh> meshes, LineView style,
        Func<double, double> x, Func<double, double> y, CancellationToken token)
    {
        var visible = new StringBuilder();
        var hidden = new StringBuilder();
        var faces = new List<DrawingFace>();
        var sectionEdges = new HashSet<DrawingEdge>();
        var edges = new Dictionary<DrawingEdge, DrawingPoint?>();
        var materialPaths = new List<string>();
        int depthAxis = 3 - view.Horizontal - view.Vertical;
        Span<DrawingPoint> clipped = stackalloc DrawingPoint[4];
        foreach (var mesh in meshes)
        {
            var cuts = new HashSet<DrawingEdge>();
            var points = mesh.Vertices.Select(p => new DrawingPoint(p[view.Horizontal], p[view.Vertical], p[depthAxis])).ToArray();
            foreach (var triangle in mesh.Triangles)
            {
                token.ThrowIfCancellationRequested();
                var a = points[triangle[0]];
                var b = points[triangle[1]];
                var c = points[triangle[2]];
                if (style.SectionMm is not double plane)
                {
                    AddFace(a, b, c);
                    continue;
                }

                if (Intersect(a, b, c, plane) is { } cut) cuts.Add(cut);
                if (!style.Cutaway) continue;
                int count = ClipFace(a, b, c, plane, clipped);
                for (int i = 1; i + 1 < count; i++) AddFace(clipped[0], clipped[i], clipped[i + 1]);
            }
            sectionEdges.UnionWith(cuts);
            if (style.Cutaway && ClosedSectionPath(cuts, x, y, token) is { Length: > 0 } material)
                materialPaths.Add(material);
        }

        if (style.SectionMm is null || style.Cutaway)
        {
            var index = new FaceIndex(faces);
            int checks = 0;
            foreach (var (edge, normal) in edges)
            {
                token.ThrowIfCancellationRequested();
                if (normal is null || edge.A.X == edge.B.X && edge.A.Y == edge.B.Y) continue;
                var cover = new List<(double Start, double End)>();
                foreach (int candidate in index.Candidates(edge))
                {
                    if (++checks > 6_000_000) throw DrawingError("hidden line visibility budget exceeded");
                    if (Occluded(edge, faces[candidate]) is { } span) cover.Add(span);
                }
                double start = 0;
                foreach (var span in cover.OrderBy(s => s.Start))
                {
                    if (span.End <= start) continue;
                    if (span.Start > start) Append(visible, edge.A.Along(edge.B, start), edge.A.Along(edge.B, span.Start));
                    Append(hidden, edge.A.Along(edge.B, Math.Max(span.Start, start)), edge.A.Along(edge.B, span.End));
                    start = span.End;
                }
                if (start < 1) Append(visible, edge.A.Along(edge.B, start), edge.B);
            }
        }

        var section = new StringBuilder();
        foreach (var edge in sectionEdges) Append(section, edge.A, edge.B);

        string hatchId = "section-hatch-" + view.Name.ToLowerInvariant();
        return S("g", new XAttribute("data-quality", style.Cutaway ? "cutaway" :
                style.SectionMm.HasValue ? "section" : "hidden-lines"),
            Path(hidden, "hidden", "#536373", "5 3"),
            Path(visible, "visible", "#243444"),
            materialPaths.Count == 0 ? null : S("defs",
                S("pattern", new XAttribute("id", hatchId), new XAttribute("patternUnits", "userSpaceOnUse"),
                    new XAttribute("width", "6"), new XAttribute("height", "6"), new XAttribute("patternTransform", "rotate(45)"),
                    S("rect", new XAttribute("width", "6"), new XAttribute("height", "6"), new XAttribute("fill", "white")),
                    S("path", new XAttribute("d", "M0 0V6"), new XAttribute("stroke", "#536373"),
                        new XAttribute("stroke-width", "0.9")))),
            materialPaths.Select(material => S("path", new XAttribute("data-line", "section-material"),
                new XAttribute("d", material), new XAttribute("fill", $"url(#{hatchId})"),
                new XAttribute("fill-rule", "evenodd"))),
            Path(section, "section", "#243444"));

        void AddFace(DrawingPoint a, DrawingPoint b, DrawingPoint c)
        {
            var u = b - a;
            var v = c - a;
            var normal = new DrawingPoint(u.Y * v.Depth - u.Depth * v.Y,
                u.Depth * v.X - u.X * v.Depth, Cross(u, v));
            double magnitude = double.Hypot(double.Hypot(normal.X, normal.Y), normal.Depth);
            if (magnitude == 0) return;
            var unit = new DrawingPoint(normal.X / magnitude, normal.Y / magnitude, normal.Depth / magnitude);
            AddEdge(a, b, unit);
            AddEdge(b, c, unit);
            AddEdge(c, a, unit);
            if (normal.Depth != 0) faces.Add(new(a, b, c, normal));
        }

        void AddEdge(DrawingPoint a, DrawingPoint b, DrawingPoint unit)
        {
            var edge = DrawingEdge.Of(a, b);
            if (!edges.TryGetValue(edge, out var current))
            {
                edges.Add(edge, unit);
                return;
            }
            if (current is not { } prior)
            {
                // A third incident face makes this a non-manifold edge, so keep it.
                edges[edge] = unit;
                return;
            }
            double dot = prior.X * unit.X + prior.Y * unit.Y + prior.Depth * unit.Depth;
            if (Math.Abs(dot) >= 1 - 1e-10) edges[edge] = null;
        }

        void Append(StringBuilder path, DrawingPoint a, DrawingPoint b)
        {
            string ax = Coordinate(x(a.X)), ay = Coordinate(y(a.Y));
            string bx = Coordinate(x(b.X)), by = Coordinate(y(b.Y));
            if (ax == bx && ay == by) return;
            path.Append('M').Append(ax).Append(' ').Append(ay)
                .Append('L').Append(bx).Append(' ').Append(by);
        }

        static XElement? Path(StringBuilder path, string role, string stroke, string? dash = null) =>
            path.Length == 0 ? null : S("path", new XAttribute("data-line", role),
                new XAttribute("d", path.ToString()), new XAttribute("stroke", stroke), new XAttribute("fill", "none"),
                new XAttribute("stroke-width", "0.8"), dash == null ? null : new XAttribute("stroke-dasharray", dash));
    }

    private static string Coordinate(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static int ClipFace(DrawingPoint a, DrawingPoint b, DrawingPoint c, double plane, Span<DrawingPoint> result)
    {
        int count = 0;
        Add(a, b, plane, result, ref count);
        Add(b, c, plane, result, ref count);
        Add(c, a, plane, result, ref count);
        return count;

        static void Add(DrawingPoint a, DrawingPoint b, double plane, Span<DrawingPoint> result, ref int count)
        {
            if (a.Depth <= plane) result[count++] = a;
            if ((a.Depth < plane && b.Depth > plane) || (b.Depth < plane && a.Depth > plane))
                result[count++] = PlanePoint(a, b, plane);
        }
    }

    private static DrawingPoint PlanePoint(DrawingPoint a, DrawingPoint b, double plane)
    {
        if (a.Depth > b.Depth) (a, b) = (b, a);
        return a.Along(b, (plane - a.Depth) / (b.Depth - a.Depth)) with { Depth = plane };
    }

    private static string ClosedSectionPath(HashSet<DrawingEdge> cuts, Func<double, double> x, Func<double, double> y,
        CancellationToken token)
    {
        var links = new Dictionary<DrawingPoint, List<DrawingPoint>>();
        foreach (var edge in cuts)
        {
            if (edge.A == edge.B) continue;
            Link(edge.A, edge.B);
            Link(edge.B, edge.A);
        }
        var seen = new HashSet<DrawingPoint>();
        var path = new StringBuilder();
        var pending = new Stack<DrawingPoint>();
        foreach (var first in links.Keys)
        {
            token.ThrowIfCancellationRequested();
            if (!seen.Add(first)) continue;
            pending.Push(first);
            bool closed = true;
            int size = 0;
            while (pending.TryPop(out var point))
            {
                var neighbors = links[point];
                closed &= neighbors.Count == 2;
                size++;
                foreach (var next in neighbors)
                    if (seen.Add(next)) pending.Push(next);
            }
            if (!closed || size < 3) continue;

            Append('M', first);
            DrawingPoint previous = first;
            DrawingPoint current = links[first][0];
            while (current != first)
            {
                Append('L', current);
                var neighbors = links[current];
                var next = neighbors[0] == previous ? neighbors[1] : neighbors[0];
                previous = current;
                current = next;
            }
            path.Append('Z');
        }
        return path.ToString();

        void Link(DrawingPoint from, DrawingPoint to)
        {
            if (!links.TryGetValue(from, out var neighbors)) links.Add(from, neighbors = []);
            neighbors.Add(to);
        }

        void Append(char op, DrawingPoint point) =>
            path.Append(op).Append(Coordinate(x(point.X))).Append(' ').Append(Coordinate(y(point.Y)));
    }

    private static double Cross(DrawingPoint a, DrawingPoint b) => a.X * b.Y - a.Y * b.X;

    private static DrawingEdge? Intersect(DrawingPoint a, DrawingPoint b, DrawingPoint c, double plane)
    {
        if (a.Depth == plane && b.Depth == plane && c.Depth == plane) return null;
        Span<DrawingPoint> points = stackalloc DrawingPoint[3];
        int count = 0;
        Add(a, b, plane, points, ref count);
        Add(b, c, plane, points, ref count);
        Add(c, a, plane, points, ref count);
        return count == 2 ? DrawingEdge.Of(points[0], points[1]) : null;

        static void Add(DrawingPoint a, DrawingPoint b, double plane, Span<DrawingPoint> points, ref int count)
        {
            if (a.Depth == plane) points[count++] = a;
            if ((a.Depth < plane && b.Depth > plane) || (b.Depth < plane && a.Depth > plane))
            {
                points[count++] = PlanePoint(a, b, plane);
            }
        }
    }

    private static (double, double)? Occluded(DrawingEdge edge, DrawingFace face)
    {
        double lower = 0, upper = 1;
        double sign = Math.Sign(face.Area);
        if (!Clip(Cross(face.B - face.A, edge.A - face.A) * sign, Cross(face.B - face.A, edge.B - face.A) * sign) ||
            !Clip(Cross(face.C - face.B, edge.A - face.B) * sign, Cross(face.C - face.B, edge.B - face.B) * sign) ||
            !Clip(Cross(face.A - face.C, edge.A - face.C) * sign, Cross(face.A - face.C, edge.B - face.C) * sign))
            return null;

        double scale = Math.Max(1, Math.Max(Math.Abs(face.A.Depth), Math.Max(Math.Abs(edge.A.Depth), Math.Abs(edge.B.Depth))));
        double epsilon = Math.Max(1e-9, scale * 4e-15);
        return Clip(DepthGap(edge.A) - epsilon, DepthGap(edge.B) - epsilon) ? (lower, upper) : null;

        // Positive depth is nearer the viewer. Depth varies linearly over a projected face.
        double DepthGap(DrawingPoint point)
        {
            var delta = point - face.A;
            return -(face.Normal.X * delta.X + face.Normal.Y * delta.Y) / face.Area - delta.Depth;
        }

        bool Clip(double a, double b)
        {
            if (a < 0 && b < 0) return false;
            if (a < 0) lower = Math.Max(lower, a / (a - b));
            else if (b < 0) upper = Math.Min(upper, a / (a - b));
            return lower < upper;
        }
    }

    private sealed class FaceIndex
    {
        private const int Size = 24;
        private readonly List<int>?[] bins = new List<int>[Size * Size];
        private readonly double minX, minY, width, height;

        internal FaceIndex(List<DrawingFace> faces)
        {
            if (faces.Count == 0) return;
            minX = faces.Min(f => Math.Min(f.A.X, Math.Min(f.B.X, f.C.X)));
            minY = faces.Min(f => Math.Min(f.A.Y, Math.Min(f.B.Y, f.C.Y)));
            width = faces.Max(f => Math.Max(f.A.X, Math.Max(f.B.X, f.C.X))) - minX;
            height = faces.Max(f => Math.Max(f.A.Y, Math.Max(f.B.Y, f.C.Y))) - minY;
            for (int i = 0; i < faces.Count; i++)
            {
                var f = faces[i];
                foreach (int cell in Cells(Math.Min(f.A.X, Math.Min(f.B.X, f.C.X)), Math.Min(f.A.Y, Math.Min(f.B.Y, f.C.Y)),
                    Math.Max(f.A.X, Math.Max(f.B.X, f.C.X)), Math.Max(f.A.Y, Math.Max(f.B.Y, f.C.Y))))
                    (bins[cell] ??= []).Add(i);
            }
        }

        internal IEnumerable<int> Candidates(DrawingEdge edge)
        {
            if (width <= 0 || height <= 0) yield break;
            var seen = new HashSet<int>();
            foreach (int cell in Cells(Math.Min(edge.A.X, edge.B.X), Math.Min(edge.A.Y, edge.B.Y),
                Math.Max(edge.A.X, edge.B.X), Math.Max(edge.A.Y, edge.B.Y)))
                if (bins[cell] is { } candidates)
                    foreach (int candidate in candidates)
                        if (seen.Add(candidate)) yield return candidate;
        }

        private IEnumerable<int> Cells(double x0, double y0, double x1, double y1)
        {
            for (int y = Cell(y0, minY, height); y <= Cell(y1, minY, height); y++)
            for (int x = Cell(x0, minX, width); x <= Cell(x1, minX, width); x++)
                yield return y * Size + x;

            static int Cell(double v, double start, double span) =>
                (int)Math.Clamp((v - start) / span * Size, 0, Size - 1);
        }
    }
}
