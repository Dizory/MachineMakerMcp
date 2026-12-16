using ModelContextProtocol;
using Vector = MachineMakerMcp.HullContact.Vector;

namespace MachineMakerMcp;

internal static class ChStandaloneHull
{
    // Both tolerances are relative to the longest side of the source OSD bounds.
    private const double VisibilityTolerance = 1e-13;
    private const double VolumeTolerance = 1e-12;
    private const int WorkLimit = 50_000_000;

    internal sealed record Result(HullContact.Hull Geometry, string? FallbackReason);

    private sealed record Face(int A, int B, int C, Vector Normal)
    {
        internal List<int> Outside { get; } = [];
    }

    internal static Result Build(double[][] source, int vertexLimit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source.Length < 4) throw new McpException("CH_DEGENERATE_MESH");
        var min = new Vector(double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
        var max = new Vector(double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity);
        foreach (var p in source)
        {
            token.ThrowIfCancellationRequested();
            min = new(Math.Min(min.X, p[0]), Math.Min(min.Y, p[1]), Math.Min(min.Z, p[2]));
            max = new(Math.Max(max.X, p[0]), Math.Max(max.Y, p[1]), Math.Max(max.Z, p[2]));
        }
        double size = (max - min).MaxComponent;
        if (!(size > 0) || !double.IsFinite(size)) throw new McpException("CH_DEGENERATE_MESH");
        var points = new Vector[source.Length];
        for (int i = 0; i < points.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            points[i] = (new Vector(source[i][0], source[i][1], source[i][2]) - min) / size;
        }

        int a = Farthest(p => (p - points[0]).Dot(p - points[0])).Index;
        int b = Farthest(p => (p - points[a]).Dot(p - points[a])).Index;
        Vector direction = (points[b] - points[a]).Unit();
        var (c, lineDistance) = Farthest(p => (p - points[a]).Cross(direction).MaxComponent);
        if (lineDistance <= VolumeTolerance) throw new McpException("CH_DEGENERATE_MESH");
        var normal = direction.Cross(points[c] - points[a]).Unit();
        var (d, planeDistance) = Farthest(p => Math.Abs(normal.Dot(p - points[a])));
        if (planeDistance <= VolumeTolerance) throw new McpException("CH_DEGENERATE_MESH");

        Vector inside = (points[a] + points[b] + points[c] + points[d]) / 4;
        var faces = new List<Face> { Seed(a, b, c), Seed(a, d, b), Seed(a, c, d), Seed(b, d, c) };
        int work = 0;
        for (int i = 0; i < points.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!Assign(i, faces)) return Box(min, max, "geometryBudget");
        }

        // Grow the hull by replacing the visible faces with a fan from their boundary to an exterior point.
        while (faces.Find(face => face.Outside.Count != 0) is { } seed)
        {
            token.ThrowIfCancellationRequested();
            int eye = seed.Outside[0];
            double distance = Distance(seed, eye);
            foreach (int candidate in seed.Outside)
            {
                double candidateDistance = Distance(seed, candidate);
                if (candidateDistance <= distance) continue;
                eye = candidate;
                distance = candidateDistance;
            }
            if (work + seed.Outside.Count > WorkLimit) return Box(min, max, "geometryBudget");
            work += seed.Outside.Count;

            var horizon = new Dictionary<(int, int), (int From, int To)>();
            var remaining = new List<Face>(faces.Count);
            var reassign = new List<int>();
            foreach (var face in faces)
            {
                if (Distance(face, eye) <= VisibilityTolerance)
                {
                    remaining.Add(face);
                    continue;
                }
                if (!Edge(face.A, face.B) || !Edge(face.B, face.C) || !Edge(face.C, face.A))
                    return Box(min, max, "numericDegeneracy");
                reassign.AddRange(face.Outside);
            }
            if (horizon.Count < 3) return Box(min, max, "numericDegeneracy");
            foreach (var (from, to) in horizon.Values)
            {
                Vector cross = (points[to] - points[from]).Cross(points[eye] - points[from]);
                if (cross.MaxComponent == 0) return Box(min, max, "numericDegeneracy");
                Vector outward = cross.Unit();
                if (outward.Dot(inside - points[from]) >= 0) return Box(min, max, "numericDegeneracy");
                remaining.Add(new(from, to, eye, outward));
            }
            // A closed triangular convex surface has F = 2V - 4. Stop before exceeding the CH reader budget.
            if (remaining.Count > 2 * vertexLimit - 4) return Box(min, max, "vertexLimit");
            foreach (int point in reassign)
            {
                token.ThrowIfCancellationRequested();
                if (point != eye && !Assign(point, remaining)) return Box(min, max, "geometryBudget");
            }
            faces = remaining;

            bool Edge(int from, int to)
            {
                var key = (Math.Min(from, to), Math.Max(from, to));
                if (horizon.Remove(key, out var opposite)) return opposite == (to, from);
                horizon.Add(key, (from, to));
                return true;
            }
        }

        // Independently check all source vertices against the output halfspaces, including points
        // that were almost coplanar with a face that no longer exists.
        foreach (var face in faces)
        {
            if (work + points.Length > WorkLimit) return Box(min, max, "geometryBudget");
            work += points.Length;
            for (int i = 0; i < points.Length; i++)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                if (Distance(face, i) > VisibilityTolerance) return Box(min, max, "numericDegeneracy");
            }
        }

        var vertices = new List<double[]>();
        var indices = new Dictionary<int, int>();
        var triangles = faces.Select(f => new[] { Index(f.A), Index(f.B), Index(f.C) }).ToArray();
        var result = new HullContact.Hull([.. vertices], triangles);
        try { _ = HullContact.Prepare(result, token); }
        catch (InvalidDataException) { return Box(min, max, "numericDegeneracy"); }
        return new(result, null);

        double Distance(Face face, int point) => face.Normal.Dot(points[point] - points[face.A]);

        bool Assign(int point, List<Face> targets)
        {
            Face? selected = null;
            double farthest = VisibilityTolerance;
            if (work + targets.Count > WorkLimit) return false;
            work += targets.Count;
            foreach (var face in targets)
            {
                double distance = Distance(face, point);
                if (distance <= farthest) continue;
                selected = face;
                farthest = distance;
            }
            selected?.Outside.Add(point);
            return true;
        }

        (int Index, double Distance) Farthest(Func<Vector, double> metric)
        {
            int index = 0;
            double farthest = -1;
            for (int i = 0; i < points.Length; i++)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                double value = metric(points[i]);
                if (value <= farthest) continue;
                index = i;
                farthest = value;
            }
            return (index, farthest);
        }

        Face Seed(int i, int j, int k)
        {
            Vector n = (points[j] - points[i]).Cross(points[k] - points[i]).Unit();
            return n.Dot(inside - points[i]) < 0 ? new(i, j, k, n) : new(i, k, j, n * -1);
        }

        int Index(int point)
        {
            if (indices.TryGetValue(point, out int index)) return index;
            index = vertices.Count;
            vertices.Add(source[point]);
            indices.Add(point, index);
            return index;
        }
    }

    private static Result Box(Vector min, Vector max, string reason) => new(new HullContact.Hull(
        [
            [min.X, min.Y, min.Z], [max.X, min.Y, min.Z], [max.X, max.Y, min.Z], [min.X, max.Y, min.Z],
            [min.X, min.Y, max.Z], [max.X, min.Y, max.Z], [max.X, max.Y, max.Z], [min.X, max.Y, max.Z]
        ],
        [
            [0, 3, 2], [0, 2, 1], [4, 5, 6], [4, 6, 7], [0, 1, 5], [0, 5, 4],
            [1, 2, 6], [1, 6, 5], [2, 3, 7], [2, 7, 6], [3, 0, 4], [3, 4, 7]
        ]), reason);
}
