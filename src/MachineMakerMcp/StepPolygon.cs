using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class StepPolygon
{
    // Ear clipping after dropping the normal's dominant component. Keep the
    // original vertex numbers and let StepTriangle check every resulting plane.
    internal static IEnumerable<(int A,int B,int C)> Split(double[][] points, double[] normal, CancellationToken token)
    {
        int count = points.Length;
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
        for (int a = 0; a < count; a++)
        {
            int b = (a+1)%count;
            for (int c = a+2; c < count; c++)
            {
                int d = (c+1)%count;
                if (d == a || Separate(x,a,b,c,d) || Separate(y,a,b,c,d)) continue;
                if (!OneSide(a,b,c,d) && !OneSide(c,d,a,b))
                    throw new McpException("STEP_FACET_SELF_INTERSECTION");
            }
        }
        var active = Enumerable.Range(0,count).ToList();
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
