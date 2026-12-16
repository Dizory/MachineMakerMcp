using ModelContextProtocol;
using Hull = MachineMakerMcp.ChStandaloneHull.Result;
using Vector = MachineMakerMcp.HullContact.Vector;

namespace MachineMakerMcp;

// Each cell keeps at least one uncut axis. A line parallel to it through a
// closed solid meets the original boundary at both ends, in this same cell.
// Keeping every clipped surface polygon therefore also encloses the interior.
// No sampling, vertex-only triangle assignment or artificial thickness.
internal static class ChPartition
{
    private sealed record Cell(List<Vector[]> Faces, Hull Result, double Volume, int Axes);
    private sealed record Split(Cell Left, Cell Right, double Gain);
    internal static Hull[] Build(OsdMesh mesh, int limit, int maximum, CancellationToken token)
    {
        var original = ChStandaloneHull.Build(mesh.Vertices, limit, token);
        if (maximum == 1) return [original];
        var points = mesh.Vertices.Select(p => new Vector(p[0], p[1], p[2])).ToArray();
        var faces = new List<Vector[]>(mesh.Triangles.Length);
        foreach (var t in mesh.Triangles)
        {
            token.ThrowIfCancellationRequested();
            faces.Add([points[t[0]], points[t[1]], points[t[2]]]);
        }
        var root = new Cell(faces, original, Volume(original), 0);
        // Prefer cuts that remove the largest absolute volume of free space.
        // A bore needs a first cut through its centre before either half can shrink.
        var pending = new PriorityQueue<Cell,(double,int)>();
        int order = 0;
        pending.Enqueue(root, (-root.Volume, order++));
        var finished = new List<Hull>();
        double total = root.Volume;
        int budget = 1_800_000;
        while (pending.TryDequeue(out var cell, out _))
        {
            token.ThrowIfCancellationRequested();
            if (pending.Count + finished.Count + 1 >= maximum || budget < cell.Faces.Count)
            {
                finished.Add(cell.Result);
                continue;
            }
            Split? best = null;
            double balance = 0;
            // A through bore can run along any axis. Prefer cuts across its profile over
            // splitting the extrusion length on near-equal gains.
            var dimensions = Enumerable.Range(0, 3).Where(i => (cell.Axes | (1 << i)) != 7)
                .Select(i => (Axis: i, Coordinates: cell.Faces.SelectMany(f => f).Select(p => Coord(p, i))
                    .Distinct().Order().ToArray())).OrderByDescending(entry => entry.Coordinates.Length);
            foreach (var (axis, coords) in dimensions)
            {
                int mask = cell.Axes | (1 << axis);
                if (coords.Length < 2) continue;
                double center = (coords[0] + coords[^1]) / 2;
                var candidates = new[] { center, coords[coords.Length/2], coords[coords.Length/4], coords[coords.Length*3/4] };
                foreach (double cut in candidates.Distinct())
                {
                    if (cut <= coords[0] || cut >= coords[^1] || budget < cell.Faces.Count) continue;
                    budget -= cell.Faces.Count;
                    var left = new List<Vector[]>();
                    var right = new List<Vector[]>();
                    foreach (var face in cell.Faces) Clip(face, axis, cut, left, right);
                    if (left.Count == 0 || right.Count == 0) continue;
                    Cell a, b;
                    try { a = Make(left, mask); b = Make(right, mask); }
                    catch (McpException ex) when (ex.Message == "CH_DEGENERATE_MESH") { continue; }
                    double gain = cell.Volume - (a.Volume + b.Volume);
                    double smaller = Math.Min(a.Volume, b.Volume);
                    double epsilon = cell.Volume * 1e-8;
                    if (gain < -epsilon || gain <= epsilon && (cell != root || maximum < 4)) continue;
                    if (best == null || gain > best.Gain + epsilon ||
                        Math.Abs(gain - best.Gain) <= epsilon && smaller > balance + epsilon)
                    {
                        best = new(a,b,gain);
                        balance = smaller;
                    }
                }
            }
            if (best == null) { finished.Add(cell.Result); continue; }
            total -= best.Gain;
            pending.Enqueue(best.Left, (-best.Left.Volume, order++));
            pending.Enqueue(best.Right, (-best.Right.Volume, order++));
        }
        return total < root.Volume * (1 - 1e-8) ? finished.ToArray() : [original];

        Cell Make(List<Vector[]> polys, int axes)
        {
            token.ThrowIfCancellationRequested();
            var vertices = polys.SelectMany(p => p).Distinct().Select(v => new[] { v.X, v.Y, v.Z }).ToArray();
            var hull = ChStandaloneHull.Build(vertices, limit, token);
            return new(polys, hull, Volume(hull), axes);
        }
    }

    private static double Volume(Hull hull)
    {
        var v = hull.Geometry.Vertices.Select(p => new Vector(p[0], p[1], p[2])).ToArray();
        var origin = v[0];
        return Math.Abs(hull.Geometry.Triangles.Sum(t =>
            (v[t[0]]-origin).Dot((v[t[1]]-origin).Cross(v[t[2]]-origin)))) / 6;
    }

    private static double Coord(Vector v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    private static void Clip(Vector[] polygon, int axis, double cut, List<Vector[]> left, List<Vector[]> right)
    {
        bool low = false, high = false;
        foreach (var v in polygon)
        {
            double x = Coord(v, axis);
            low |= x < cut;
            high |= x > cut;
        }
        if (!low && !high)
        {
            // Place a coincident boundary on the inward side of its normal.
            var normal = (polygon[1]-polygon[0]).Cross(polygon[2]-polygon[0]);
            (Coord(normal, axis) >= 0 ? left : right).Add(polygon);
            return;
        }
        if (!high) { left.Add(polygon); return; }
        if (!low) { right.Add(polygon); return; }
        var a = new List<Vector>(polygon.Length+1);
        var b = new List<Vector>(polygon.Length+1);
        var previous = polygon[^1];
        foreach (var current in polygon)
        {
            double p = Coord(previous, axis), q = Coord(current, axis);
            if (p < cut && q > cut || p > cut && q < cut)
            {
                // Both triangles sharing the edge compute the exact same intersection.
                var start = p < q ? previous : current;
                var end = p < q ? current : previous;
                var m = start + (end-start) * ((cut-Math.Min(p,q))/Math.Abs(p-q));
                var point = axis switch { 0 => new Vector(cut,m.Y,m.Z), 1 => new Vector(m.X,cut,m.Z),
                    _ => new Vector(m.X,m.Y,cut) };
                a.Add(point);
                b.Add(point);
            }
            if (q <= cut) a.Add(current);
            if (q >= cut) b.Add(current);
            previous = current;
        }
        left.Add(a.ToArray());
        right.Add(b.ToArray());
    }
}
