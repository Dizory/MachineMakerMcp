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
    internal const string PartitionUnavailable = "partitionUnavailable";

    private sealed record Cell(List<Vector[]> Faces, Hull Result, double Volume, int Axes);
    private sealed record Split(Cell Left, Cell Right, double Gain);
    internal static Hull[] Build(OsdMesh mesh, int limit, int maximum, CancellationToken token)
    {
        if (maximum == 1) return [ChStandaloneHull.Build(mesh.Vertices, limit, token)];
        var points = mesh.Vertices.Select(p => new Vector(p[0], p[1], p[2])).ToArray();
        var faces = new List<Vector[]>(mesh.Triangles.Length);
        foreach (var t in mesh.Triangles)
        {
            token.ThrowIfCancellationRequested();
            faces.Add([points[t[0]], points[t[1]], points[t[2]]]);
        }
        Cell[]? roots = ClosedComponents(points, mesh.Triangles, faces, maximum, Make, token);
        if (roots == null)
        {
            var whole = ChStandaloneHull.Build(mesh.Vertices, limit, token);
            return [whole with { FallbackReason = whole.FallbackReason ?? PartitionUnavailable }];
        }
        // Prefer cuts that remove the largest absolute volume of free space.
        // A bore needs a first cut through its centre before either half can shrink.
        var pending = new PriorityQueue<(Cell Cell, int Root), (double Volume, int Order)>();
        int order = 0;
        var finished = new List<Hull>[roots.Length];
        var totals = new double[roots.Length];
        for (int i = 0; i < roots.Length; i++)
        {
            var start = roots[i];
            pending.Enqueue((start, i), (-start.Volume, order++));
            finished[i] = [];
            totals[i] = start.Volume;
        }
        int completed = 0;
        int budget = 1_800_000;
        while (pending.TryDequeue(out var next, out _))
        {
            token.ThrowIfCancellationRequested();
            var (cell, component) = next;
            int available = maximum - pending.Count - completed;
            if (available < 2 || budget < cell.Faces.Count)
            {
                finished[component].Add(cell.Result);
                completed++;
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
                // A cut on a planar wall can remove a whole recess with one split.
                // Rank walls by projected area before applying the shared work budget.
                var walls = new Dictionary<double, double>();
                foreach (var face in cell.Faces)
                {
                    double level = Coord(face[0], axis);
                    if (level <= coords[0] || level >= coords[^1] || !face.All(p => Coord(p, axis) == level))
                        continue;
                    double area = 0;
                    for (int i = 1; i + 1 < face.Length; i++)
                        area += Math.Abs(Coord((face[i]-face[0]).Cross(face[i+1]-face[0]), axis));
                    walls[level] = walls.GetValueOrDefault(level) + area;
                }
                var candidates = new[] { center, coords[coords.Length/2], coords[coords.Length/4], coords[coords.Length*3/4] }
                    .Concat(walls.OrderByDescending(w => w.Value).ThenBy(w => w.Key).Take(12).Select(w => w.Key));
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
                    if (gain < -epsilon || gain <= epsilon && (cell.Axes != 0 || available < 4)) continue;
                    if (best == null || gain > best.Gain + epsilon ||
                        Math.Abs(gain - best.Gain) <= epsilon && smaller > balance + epsilon)
                    {
                        best = new(a,b,gain);
                        balance = smaller;
                    }
                }
            }
            if (best == null)
            {
                finished[component].Add(cell.Result);
                completed++;
                continue;
            }
            totals[component] -= best.Gain;
            pending.Enqueue((best.Left, component), (-best.Left.Volume, order++));
            pending.Enqueue((best.Right, component), (-best.Right.Volume, order++));
        }
        return roots.SelectMany((start, i) => totals[i] < start.Volume * (1 - 1e-8)
            ? finished[i] : [start.Result]).ToArray();

        Cell Make(List<Vector[]> polys, int axes)
        {
            token.ThrowIfCancellationRequested();
            var vertices = polys.SelectMany(p => p).Distinct().Select(v => new[] { v.X, v.Y, v.Z }).ToArray();
            var hull = ChStandaloneHull.Build(vertices, limit, token);
            return new(polys, hull, Volume(hull), axes);
        }
    }

    private static Cell[]? ClosedComponents(Vector[] points, int[][] triangles, List<Vector[]> faces, int maximum,
        Func<List<Vector[]>, int, Cell> make, CancellationToken token)
    {
        // Weld exact coordinates even when the mesh uses separate indices on each face.
        // Nearby distinct vertices can describe a deliberate gap.
        var ids = new Dictionary<Vector, int>();
        var vertex = new int[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!ids.TryGetValue(points[i], out int id)) ids.Add(points[i], id = ids.Count);
            vertex[i] = id;
        }
        var parents = Enumerable.Range(0, ids.Count).ToArray();
        var weights = new int[ids.Count];
        Array.Fill(weights, 1);
        int count = ids.Count;
        foreach (var t in triangles)
        {
            token.ThrowIfCancellationRequested();
            Join(vertex[t[0]], vertex[t[1]]);
            Join(vertex[t[0]], vertex[t[2]]);
        }
        if (count > maximum) return null;

        var edges = new Dictionary<(int Low, int High), byte>();
        var groups = new Dictionary<int, List<Vector[]>>();
        for (int i = 0; i < triangles.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var t = triangles[i];
            int a = vertex[t[0]], b = vertex[t[1]], c = vertex[t[2]];
            var face = faces[i];
            if (a == b || b == c || c == a || (face[1] - face[0]).Cross(face[2] - face[0]).MaxComponent == 0 ||
                !AddEdge(a, b) || !AddEdge(b, c) || !AddEdge(c, a))
                return null;
            int leader = Find(a);
            if (!groups.TryGetValue(leader, out var group)) groups.Add(leader, group = []);
            group.Add(face);
        }
        // A missing component here represents vertices with no faces. Keep the
        // previous path so those positions are not dropped by component extraction.
        if (groups.Count != count || edges.Values.Any(state => state != 3)) return null;

        var result = new List<Cell>(count);
        foreach (var group in groups.Values)
        {
            token.ThrowIfCancellationRequested();
            Vector origin = group[0][0];
            double orientation = 0;
            foreach (var face in group)
                orientation += (face[0] - origin).Dot((face[1] - origin).Cross(face[2] - origin));
            if (orientation == 0 || !double.IsFinite(orientation)) return null;
            // Coincident clip faces use the outward normal to choose which side
            // contains material. Reverse consistently inward source winding.
            if (orientation < 0)
                for (int i = 0; i < group.Count; i++)
                {
                    var face = group[i];
                    group[i] = [face[0], face[2], face[1]];
                }
            try
            {
                var cell = make(group, 0);
                if (cell.Result.FallbackReason != null || !(cell.Volume > 0) || !double.IsFinite(cell.Volume))
                    return null;
                result.Add(cell);
            }
            catch (McpException ex) when (ex.Message == "CH_DEGENERATE_MESH") { return null; }
        }
        return result.ToArray();

        int Find(int item)
        {
            while (parents[item] != item)
            {
                parents[item] = parents[parents[item]];
                item = parents[item];
            }
            return item;
        }

        void Join(int a, int b)
        {
            a = Find(a);
            b = Find(b);
            if (a == b) return;
            if (weights[a] < weights[b]) (a, b) = (b, a);
            parents[b] = a;
            weights[a] += weights[b];
            count--;
        }

        bool AddEdge(int from, int to)
        {
            var edge = (Math.Min(from, to), Math.Max(from, to));
            byte direction = from < to ? (byte)1 : (byte)2;
            byte state = edges.GetValueOrDefault(edge);
            if ((state & direction) != 0) return false;
            edges[edge] = (byte)(state | direction);
            return true;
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
            double normal = 0;
            for (int i = 1; i + 1 < polygon.Length; i++)
                normal += Coord((polygon[i]-polygon[0]).Cross(polygon[i+1]-polygon[0]), axis);
            (normal >= 0 ? left : right).Add(polygon);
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
