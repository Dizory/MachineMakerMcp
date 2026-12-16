using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed class StepPlacements(bool converting = false)
{
    private const int MaxRecords = 200_000;
    private const double OrthogonalityTolerance = 1e-9;

    private readonly Dictionary<int, int> shapesByOwner = [];
    private readonly Dictionary<int, int> representationsByShape = [];
    private readonly Dictionary<int, ShapeRepresentation> representations = [];
    private readonly Dictionary<int, int> relationsByShape = [];
    private readonly HashSet<int> dependentRelations = [];
    private readonly Dictionary<int, RepresentationRelation> relations = [];
    private readonly Dictionary<int, Transformation> transforms = [];
    private readonly Dictionary<int, AxisPlacement> axes = [];
    private readonly Dictionary<int, StepVector> vectors = [];
    private readonly Dictionary<int, int[]> contexts = [];
    private readonly Dictionary<int, int> units = [];
    private int recordCount;

    internal void Shape(int id, int owner) => Add(shapesByOwner, owner, id);

    internal void ShapeDefinition(int shape, int rep) => Add(representationsByShape, shape, rep);

    internal void Representation(int id, int[] items, int context, bool faceted)
    {
        var itemSet = new HashSet<int>(items);
        if (itemSet.Count != items.Length) throw new McpException("STEP_PLACEMENT_LINK");
        Add(representations, id, new ShapeRepresentation(itemSet, context, faceted));
    }

    internal void Dependent(int relation, int shape)
    {
        Add(relationsByShape, shape, relation);
        if (!dependentRelations.Add(relation)) throw new McpException("STEP_PLACEMENT_LINK");
    }

    internal void Relation(int id, int childRep, int parentRep, int transform) =>
        Add(relations, id, new RepresentationRelation(childRep, parentRep, transform));

    internal void Transform(int id, int from, int to) => Add(transforms, id, new Transformation(from, to));

    internal void Axis(int id, int point, int z, int x) => Add(axes, id, new AxisPlacement(point, z, x));

    internal void Vector(int id, bool point, double[] values)
    {
        if (values.Length != 3) throw new McpException("STEP_PLACEMENT_AXIS");
        Add(vectors, id, new StepVector(point, new Coordinates(values[0], values[1], values[2])));
    }

    internal void Context(int id, int[] units) => Add(contexts, id, units, "STEP_PLACEMENT_UNITS");

    internal void Unit(int id, int scale) => Add(units, id, scale, "STEP_PLACEMENT_UNITS");

    internal sealed record Result(int SourceToMm, IReadOnlyList<Placement> Placements)
    {
        internal string Serialize(string sourceSha256) => JsonSerializer.Serialize(new
        {
            schema = "mm.step-placements/1",
            sourceSha256,
            units = "mm",
            SourceToMm,
            converterRun = false,
            geometryChecked = false,
            Placements
        }, JsonSerializerOptions.Web);
    }

    internal Result Resolve(IReadOnlyList<StepStructure.Occurrence> occurrences, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (occurrences.Count < 2) throw new McpException("STEP_PLACEMENT_LINK");
        // The supported subset assigns one distinct representation to each
        // definition and one dependent relationship to each usage record.
        if (representationsByShape.Values.Distinct().Count() != representationsByShape.Count ||
            occurrences.Select(o => o.DefinitionId).Distinct().Count() != representationsByShape.Count ||
            relationsByShape.Count != relations.Count ||
            shapesByOwner.Count != representationsByShape.Count + relationsByShape.Count)
            throw new McpException("STEP_PLACEMENT_LINK");

        var placements = new List<Placement>(occurrences.Count - 1);
        var parents = new Stack<ParentPlacement>();
        var scaleByContext = new Dictionary<int, int>();
        var frameByAxis = new Dictionary<int, Frame>();
        var transformByUsage = new Dictionary<int, Frame>();

        int rootRepresentationId = DefinitionRepresentation(occurrences[0].DefinitionId);
        int sourceToMm = ContextScale(GetLink(representations, rootRepresentationId).Context);
        parents.Push(new ParentPlacement(rootRepresentationId, Frame.Identity));

        for (int index = 1; index < occurrences.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            StepStructure.Occurrence occurrence = occurrences[index];
            int depth = occurrence.Path.Length;
            while (parents.Count > depth) parents.Pop();
            ParentPlacement parent = parents.Peek();

            int childRepresentationId = DefinitionRepresentation(occurrence.DefinitionId);
            ShapeRepresentation child = GetLink(representations, childRepresentationId);
            if (ContextScale(child.Context) != sourceToMm) throw new McpException("STEP_PLACEMENT_UNITS");

            int usage = occurrence.Path[^1];
            if (!transformByUsage.TryGetValue(usage, out Frame relative))
            {
                int shapeId = GetLink(shapesByOwner, usage);
                int relationId = GetLink(relationsByShape, shapeId);
                RepresentationRelation relation = GetLink(relations, relationId);
                if (relation.Child != childRepresentationId || relation.Parent != parent.RepresentationId)
                    throw new McpException("STEP_PLACEMENT_LINK");

                Transformation transform = GetLink(transforms, relation.Transform);
                ShapeRepresentation parentRepresentation = GetLink(representations, parent.RepresentationId);
                if (!child.Items.Contains(transform.From) || !parentRepresentation.Items.Contains(transform.To))
                    throw new McpException("STEP_PLACEMENT_LINK");

                Frame from = ResolveFrame(transform.From);
                Frame to = ResolveFrame(transform.To);
                relative = to.Compose(from.Inverse());
                transformByUsage.Add(usage, relative);
            }

            Frame world = parent.World.Compose(relative);
            if (!world.IsFinite) throw new McpException("STEP_PLACEMENT_AXIS");
            placements.Add(new Placement(occurrence.Path, occurrence.DefinitionId, occurrence.Leaf, world.ToMatrix()));
            parents.Push(new ParentPlacement(childRepresentationId, world));
        }

        if (transformByUsage.Count != relationsByShape.Count) throw new McpException("STEP_PLACEMENT_LINK");
        return new Result(sourceToMm, placements);

        int ContextScale(int contextId)
        {
            if (scaleByContext.TryGetValue(contextId, out int scale)) return scale;
            if (!contexts.TryGetValue(contextId, out int[]? contextUnits) || contextUnits.Length != 3)
                throw new McpException("STEP_PLACEMENT_UNITS");

            bool radian = false;
            bool steradian = false;
            foreach (int unitId in contextUnits)
            {
                switch (units.GetValueOrDefault(unitId))
                {
                    case 1 or 10 or 1000 when scale == 0:
                        scale = units[unitId];
                        break;
                    case -1 when !radian:
                        radian = true;
                        break;
                    case -2 when !steradian:
                        steradian = true;
                        break;
                    default:
                        throw new McpException("STEP_PLACEMENT_UNITS");
                }
            }

            scaleByContext.Add(contextId, scale);
            return scale;
        }

        Frame ResolveFrame(int id)
        {
            if (frameByAxis.TryGetValue(id, out Frame frame)) return frame;
            AxisPlacement axis = GetLink(axes, id);
            Coordinates origin = ResolveVector(axis.Point, point: true) * sourceToMm;
            Coordinates z = ResolveVector(axis.Z, point: false).Normalize();
            Coordinates x = ResolveVector(axis.X, point: false).Normalize();
            if (!origin.IsFinite || Math.Abs(z.Dot(x)) > OrthogonalityTolerance)
                throw new McpException("STEP_PLACEMENT_AXIS");

            Coordinates y = z.Cross(x).Normalize();
            x = y.Cross(z).Normalize();
            frame = new Frame(x, y, z, origin);
            frameByAxis.Add(id, frame);
            return frame;
        }
    }

    private int DefinitionRepresentation(int definition) =>
        GetLink(representationsByShape, GetLink(shapesByOwner, definition));

    internal ShapeRepresentation ShapeFor(int definition) =>
        GetLink(representations, DefinitionRepresentation(definition));

    internal bool IsAxis(int id) => axes.ContainsKey(id);

    internal double[] FacetVector(int id, bool point)
    {
        if (!vectors.TryGetValue(id, out var vector) || vector.Point != point)
            throw new McpException("STEP_FACET_LINK");
        return [vector.Value.X, vector.Value.Y, vector.Value.Z];
    }

    internal (double[] Origin, double[] Z, double[] X) FacetPlane(int id)
    {
        if (!axes.TryGetValue(id, out var axis)) throw new McpException("STEP_FACET_LINK");
        return (FacetVector(axis.Point, true), FacetVector(axis.Z, false), FacetVector(axis.X, false));
    }

    private Coordinates ResolveVector(int id, bool point)
    {
        StepVector vector = GetLink(vectors, id);
        if (vector.Point != point) throw new McpException("STEP_PLACEMENT_LINK");
        if (!vector.Value.IsFinite) throw new McpException("STEP_PLACEMENT_AXIS");
        return vector.Value;
    }

    private void Add<T>(Dictionary<int, T> records, int key, T value, string error = "STEP_PLACEMENT_LINK")
    {
        if (recordCount == (converting ? 2_000_000 : MaxRecords)) throw new McpException("STEP_PLACEMENT_LIMIT");
        if (!records.TryAdd(key, value)) throw new McpException(error);
        recordCount++;
    }

    private static T GetLink<T>(Dictionary<int, T> records, int id) =>
        records.TryGetValue(id, out var value) ? value : throw new McpException("STEP_PLACEMENT_LINK");

    internal sealed record ShapeRepresentation(IReadOnlySet<int> Items, int Context, bool Faceted);
    private readonly record struct RepresentationRelation(int Child, int Parent, int Transform);
    private readonly record struct Transformation(int From, int To);
    private readonly record struct AxisPlacement(int Point, int Z, int X);
    private readonly record struct StepVector(bool Point, Coordinates Value);
    private readonly record struct ParentPlacement(int RepresentationId, Frame World);
    internal sealed record Placement(int[] Path, int DefinitionId, bool Leaf, double[] Matrix);

    private readonly record struct Coordinates(double X, double Y, double Z)
    {
        internal bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);

        internal double Dot(Coordinates other) => X * other.X + Y * other.Y + Z * other.Z;

        internal Coordinates Cross(Coordinates other) =>
            new(Y * other.Z - Z * other.Y, Z * other.X - X * other.Z, X * other.Y - Y * other.X);

        internal Coordinates Normalize()
        {
            double largest = Math.Max(Math.Abs(X), Math.Max(Math.Abs(Y), Math.Abs(Z)));
            if (largest == 0 || !double.IsFinite(largest)) throw new McpException("STEP_PLACEMENT_AXIS");
            var scaled = new Coordinates(X / largest, Y / largest, Z / largest);
            return scaled * (1 / Math.Sqrt(scaled.Dot(scaled)));
        }

        public static Coordinates operator +(Coordinates left, Coordinates right) =>
            new(left.X + right.X, left.Y + right.Y, left.Z + right.Z);

        public static Coordinates operator *(Coordinates vector, double scale) =>
            new(vector.X * scale, vector.Y * scale, vector.Z * scale);
    }

    private readonly record struct Frame(Coordinates X, Coordinates Y, Coordinates Z, Coordinates Origin)
    {
        internal static Frame Identity => new(new(1, 0, 0), new(0, 1, 0), new(0, 0, 1), default);

        internal bool IsFinite => X.IsFinite && Y.IsFinite && Z.IsFinite && Origin.IsFinite;

        internal Frame Inverse() => new(
            new(X.X, Y.X, Z.X),
            new(X.Y, Y.Y, Z.Y),
            new(X.Z, Y.Z, Z.Z),
            new(-X.Dot(Origin), -Y.Dot(Origin), -Z.Dot(Origin)));

        internal Frame Compose(Frame right) =>
            new(Rotate(right.X), Rotate(right.Y), Rotate(right.Z), Rotate(right.Origin) + Origin);

        internal double[] ToMatrix() =>
        [
            X.X, Y.X, Z.X, Origin.X,
            X.Y, Y.Y, Z.Y, Origin.Y,
            X.Z, Y.Z, Z.Z, Origin.Z,
            0, 0, 0, 1
        ];

        private Coordinates Rotate(Coordinates vector) => X * vector.X + Y * vector.Y + Z * vector.Z;
    }
}
