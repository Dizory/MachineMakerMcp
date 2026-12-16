using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Resolve the referenced planar loops without trying
// to tessellate curved surfaces or infer a closed body from a shell name.
internal sealed class StepFacets(bool polygons = false)
{
    private const int MaxRecords = 100_000;
    internal const int MaxTriangles = 4096;
    internal const int MaxParts = 256;
    internal bool Polygons => polygons;
    private readonly HashSet<int> reversed = [];
    internal void Reverse(int id) => reversed.Add(id);
    private readonly Dictionary<int, int> solids = [];
    private readonly Dictionary<int, int[]> shells = [];
    private readonly Dictionary<int, Surface> faces = [];
    private readonly Dictionary<int, Boundary> bounds = [];
    private readonly Dictionary<int, int[]> loops = [];
    private readonly Dictionary<int, int> planes = [];
    private int count;

    internal void Solid(int id, int shell) => Add(solids, id, shell);
    internal void Shell(int id, int[] ids) => Add(shells, id, ids);
    internal void Face(int id, int[] boundIds, int plane) => Add(faces, id, new Surface(boundIds, plane));
    internal void Bound(int id, int loop, bool outer) => Add(bounds, id, new Boundary(loop, outer));
    internal void Plane(int id, int axis) => Add(planes, id, axis);

    internal void Loop(int id, int[] points)
    {
        if (points.Length < 3 || points.Length > (polygons ? 256 : 4)) throw new McpException("STEP_FACET_FORMAT");
        for (int i = 1; i < points.Length; i++)
            if (Array.IndexOf(points, points[i], 0, i) >= 0)
                throw new McpException("STEP_FACET_LINK");
        Add(loops, id, points);
    }

    private void Add<T>(Dictionary<int, T> records, int id, T record)
    {
        if (++count > (polygons ? 2_000_000 : MaxRecords)) throw new McpException("STEP_FACET_LIMIT");
        records.Add(id, record); // StepStructure already enforces globally unique record IDs.
    }

    private static T Link<T>(Dictionary<int, T> records, int id) =>
        records.TryGetValue(id, out var item) ? item : throw new McpException("STEP_FACET_LINK");

    internal sealed record Result(int SourceToMm, IReadOnlyList<Part> Parts,
        IReadOnlyList<StepStructure.Occurrence> Occurrences)
    {
        internal int TriangleCount => Parts.Sum(p => p.Triangles.Length);

        internal string Serialize(string sourceSha256) => JsonSerializer.Serialize(new
        {
            schema = "mm.step-facets/1",
            sourceSha256,
            units = "mm",
            SourceToMm,
            frame = "assembly-root",
            converterRun = false,
            topologyChecked = false,
            TriangleCount,
            Parts
        }, JsonSerializerOptions.Web);
    }

    internal IReadOnlyList<Part> Resolve(StepPlacements model, int rootId, StepPlacements.Result resolved,
        CancellationToken token)
    {
        // Inspect representation contents once per definition. Reuse the
        // source references, never the transformed points of a sibling.
        var byDefinition = new Dictionary<int, int>();
        var parts = new List<Part>();
        int expanded = 0;
        ResolveSolid(rootId, false);
        foreach (var placement in resolved.Placements)
        {
            token.ThrowIfCancellationRequested();
            int solid = ResolveSolid(placement.DefinitionId, placement.Leaf);
            if (!placement.Leaf) continue;
            var ids = Link(shells, Link(solids, solid));
            int triangleCount = CountTriangles(ids, (polygons ? StepWorker.TriangleLimit : MaxTriangles) - expanded, token);
            expanded += triangleCount;
            var triangles = new Triangle[triangleCount];
            var used = new HashSet<int>();
            int triangleIndex = 0;
            foreach (int faceId in ids)
            {
                token.ThrowIfCancellationRequested();
                var face = Link(faces, faceId);
                if (!used.Add(faceId)) throw new McpException("STEP_FACET_LINK");
                var rings = new List<int[]>();
                foreach (int boundId in face.Bounds)
                {
                    var bound = Link(bounds, boundId);
                    if (!used.Add(boundId) || !used.Add(bound.Loop))
                        throw new McpException("STEP_FACET_LINK");
                    int[] idsInLoop = Link(loops, bound.Loop);
                    if (reversed.Contains(boundId)) idsInLoop = idsInLoop.Reverse().ToArray();
                    if (bound.Outer) rings.Insert(0, idsInLoop);
                    else rings.Add(idsInLoop);
                }
                if (face.Bounds.Count(id => Link(bounds, id).Outer) != 1)
                    throw new McpException("STEP_FACET_FORMAT");
                int[] pointIds = rings.SelectMany(ring => ring).ToArray();
                var points = Array.ConvertAll(pointIds, p => model.FacetVector(p, true));
                var plane = model.FacetPlane(Link(planes, face.Plane));
                var normal = reversed.Contains(faceId) ? plane.Z.Select(v => -v).ToArray() : plane.Z;
                if (polygons && pointIds.Length >= 4)
                {
                    foreach (var (a,b,c) in StepPolygon.Split(points, normal,
                        rings.Select(ring => ring.Length).ToArray(), token))
                    {
                        var vertices = StepTriangle.Transform([points[a],points[b],points[c]], plane.Origin,
                            normal, plane.X, resolved.SourceToMm, placement.Matrix);
                        triangles[triangleIndex++] = new(faceId, [pointIds[a],pointIds[b],pointIds[c]], vertices);
                    }
                    continue;
                }
                var transformed = StepTriangle.Transform(points, plane.Origin, normal, plane.X,
                    resolved.SourceToMm, placement.Matrix);
                if (pointIds.Length == 3)
                {
                    triangles[triangleIndex++] = new Triangle(faceId, pointIds, transformed);
                }
                else
                {
                    triangles[triangleIndex++] = new Triangle(faceId,
                        [pointIds[0], pointIds[1], pointIds[2]], [transformed[0], transformed[1], transformed[2]]);
                    triangles[triangleIndex++] = new Triangle(faceId,
                        [pointIds[0], pointIds[2], pointIds[3]], [transformed[0], transformed[2], transformed[3]]);
                }
            }
            parts.Add(new Part(placement.Path, placement.DefinitionId, solid, triangles));
        }
        return parts;

        int ResolveSolid(int definition, bool leaf)
        {
            if (byDefinition.TryGetValue(definition, out int known)) return known;
            var rep = model.ShapeFor(definition);
            if (rep.Faceted != leaf) throw new McpException("STEP_FACET_LINK");
            int found = 0;
            foreach (int item in rep.Items)
            {
                if (model.IsAxis(item)) continue;
                if (!leaf || found != 0 || !solids.ContainsKey(item)) throw new McpException("STEP_FACET_LINK");
                found = item;
            }
            if (leaf && found == 0) throw new McpException("STEP_FACET_LINK");
            byDefinition.Add(definition, found);
            return found;
        }
    }

    private int CountTriangles(int[] faceIds, int remaining, CancellationToken token)
    {
        int triangleCount = faceIds.Length;
        if (triangleCount > remaining) throw new McpException("STEP_FACET_LIMIT");

        // Check the occurrence budget before resolving links or geometry, as for triangle shells.
        foreach (int faceId in faceIds)
        {
            token.ThrowIfCancellationRequested();
            if (!faces.TryGetValue(faceId, out var face)) continue;
            int points = 0;
            foreach (int id in face.Bounds)
            {
                if (!bounds.TryGetValue(id, out var bound) || !loops.TryGetValue(bound.Loop, out var pointIds))
                    throw new McpException("STEP_FACET_LINK");
                points += pointIds.Length;
                if (points > 256) throw new McpException("STEP_FACET_LIMIT");
            }
            // N boundary vertices and H holes produce N + 2H - 2 triangles.
            triangleCount += points + 2 * (face.Bounds.Length - 1) - 3;
            if (triangleCount > remaining) throw new McpException("STEP_FACET_LIMIT");
        }
        return triangleCount;
    }

    private readonly record struct Surface(int[] Bounds, int Plane);
    private readonly record struct Boundary(int Loop, bool Outer);
    internal sealed record Triangle(int FaceId, int[] PointIds, double[][] Points);
    internal sealed record Part(int[] Path, int DefinitionId, int SolidId, Triangle[] Triangles);
}
