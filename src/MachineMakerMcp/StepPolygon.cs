using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class StepPolygon
{
    // Ear clipping after dropping the normal's dominant component. Keep the
    // original vertex numbers and let StepTriangle check every resulting plane.
    internal static IEnumerable<(int A,int B,int C)> Split(double[][] points, double[] normal, int[] lengths, CancellationToken token)
    {
        if (points.Length > 256) throw new McpException("STEP_FACET_LIMIT");
        int k = Enumerable.Range(0,3).MaxBy(i => Math.Abs(normal[i]));
        int u = (k + 1) % 3, v = (k + 2) % 3;
        var x = points.Select(p => p[u] - points[0][u]).ToArray();
        var y = points.Select(p => (p[v] - points[0][v]) * Math.Sign(normal[k])).ToArray();
        var scale = Math.Max(x.Max() - x.Min(), y.Max() - y.Min());
        double eps = scale * scale * 1e-12;
        if (!(eps > 0) || !double.IsFinite(eps)) throw new McpException("STEP_FACET_DEGENERATE");
        double Area(int a, int b, int c) => (x[b]-x[a])*(y[c]-y[a]) - (y[b]-y[a])*(x[c]-x[a]);
        bool OneSide(int a, int b, int c, int d)
        {
            double first = Area(a,b,c), second = Area(a,b,d);
            return first > eps && second > eps || first < -eps && second < -eps;
        }
        bool Separate(double[] p, int a, int b, int c, int d) =>
            Math.Max(p[a],p[b]) < Math.Min(p[c],p[d]) || Math.Max(p[c],p[d]) < Math.Min(p[a],p[b]);
        var rings = new List<int[]>();
        int offset = 0;
        foreach (int length in lengths)
        {
            rings.Add(Enumerable.Range(offset, length).ToArray());
            offset += length;
        }

        bool Intersects(int a, int b, int c, int d) =>
            !Separate(x,a,b,c,d) && !Separate(y,a,b,c,d) && !OneSide(a,b,c,d) && !OneSide(c,d,a,b);

        bool Inside(int[] ring, double px, double py)
        {
            bool inside = false;
            for (int j = 0; j < ring.Length; j++)
            {
                int a = ring[j], b = ring[(j+1)%ring.Length];
                if ((y[a] > py) != (y[b] > py) &&
                    px < x[a] + (x[b]-x[a]) * (py-y[a]) / (y[b]-y[a])) inside = !inside;
            }
            return inside;
        }

        var edges = new List<(int A, int B)>();
        for (int i = 0; i < rings.Count; i++)
        {
            int[] ring = rings[i];
            double area = 0;
            for (int j = 0; j < ring.Length; j++)
            {
                token.ThrowIfCancellationRequested();
                int a = ring[j], b = ring[(j+1)%ring.Length];
                if (x[a] == x[b] && y[a] == y[b]) throw new McpException("STEP_FACET_DEGENERATE");
                area += x[a]*y[b] - y[a]*x[b];
                foreach (var (c,d) in edges)
                {
                    if (c == b || d == a || !Intersects(a,b,c,d)) continue;
                    throw new McpException("STEP_FACET_SELF_INTERSECTION");
                }
                edges.Add((a,b));
            }
            if (i == 0 ? area <= eps : area >= -eps) throw new McpException("STEP_FACET_PLANE");
        }

        var active = rings[0].ToList();
        foreach (var hole in rings.Skip(1))
        {
            if (!Inside(rings[0], x[hole[0]], y[hole[0]]) ||
                rings.Skip(1).Any(other => other != hole && Inside(other, x[hole[0]], y[hole[0]])))
                throw new McpException("STEP_FACET_PLANE");

            int outerIndex = -1, holeIndex = -1;
            double distance = double.PositiveInfinity;
            for (int i = 0; i < active.Count; i++)
            for (int j = 0; j < hole.Length; j++)
            {
                token.ThrowIfCancellationRequested();
                int a = active[i], b = hole[j];
                double dx = x[a]-x[b], dy = y[a]-y[b], length = dx*dx + dy*dy;
                if (length >= distance) continue;
                if (edges.Any(e => Blocks(e.A,e.B))) continue;
                double mx = (x[a]+x[b])/2, my = (y[a]+y[b])/2;
                if (!Inside(rings[0], mx, my) || rings.Skip(1).Any(ring => Inside(ring,mx,my))) continue;
                outerIndex = i;
                holeIndex = j;
                distance = length;

                bool Blocks(int c, int d)
                {
                    if (c == a || c == b || d == a || d == b)
                    {
                        // Reject a bridge running along an incident boundary or another bridge.
                        return Math.Abs(Area(a,b,c)) <= eps && Math.Abs(Area(a,b,d)) <= eps;
                    }
                    return Intersects(a,b,c,d);
                }
            }

            if (outerIndex < 0) throw new McpException("STEP_FACET_PLANE");
            edges.Add((active[outerIndex], hole[holeIndex]));
            var bridge = Enumerable.Range(0, hole.Length + 1).Select(j => hole[(holeIndex+j)%hole.Length]).ToList();
            bridge.Add(active[outerIndex]);
            active.InsertRange(outerIndex + 1, bridge);
        }
        while (active.Count > 3)
        {
            token.ThrowIfCancellationRequested();
            int n = active.Count;
            for (int i = 0; i < n; i++)
            {
                int a = active[i], b = active[(i+1)%n], c = active[(i+2)%n];
                if (!(Area(a,b,c) > eps)) continue;
                if (active.Any(j => j != a && j != b && j != c &&
                        Area(a,b,j) >= -eps && Area(b,c,j) >= -eps && Area(c,a,j) >= -eps)) continue;
                active.RemoveAt((i+1)%n);
                yield return (a,b,c);
                break;
            }
            if (n == active.Count) throw new McpException("STEP_FACET_PLANE");
        }
        if (!(Area(active[0],active[1],active[2]) > eps)) throw new McpException("STEP_FACET_PLANE");
        yield return (active[0],active[1],active[2]);
    }
}
