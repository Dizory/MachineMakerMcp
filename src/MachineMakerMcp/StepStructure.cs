using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed class StepStructure(bool converting = false)
{
    private const int MaxRecords = 1_000_000;
    private readonly int MaxStructureItems = converting ? StepWorker.NodeLimit : 4096;
    private const int MaxDepth = 32;

    private enum EntityKind : byte { Other, Formation, Context }
    private readonly Dictionary<int, EntityKind> entities = [];
    private readonly Dictionary<int, Definition> definitions = [];
    private readonly List<Usage> usages = [];

    internal void Register(int id, ReadOnlySpan<byte> type)
    {
        var kind = type.SequenceEqual("PRODUCT_DEFINITION_FORMATION"u8) ||
                   type.SequenceEqual("PRODUCT_DEFINITION_FORMATION_WITH_SPECIFIED_SOURCE"u8)
            ? EntityKind.Formation
            : type.SequenceEqual("PRODUCT_DEFINITION_CONTEXT"u8) || type.SequenceEqual("DESIGN_CONTEXT"u8)
                ? EntityKind.Context : EntityKind.Other;
        if (!entities.TryAdd(id, kind)) throw new McpException("STEP_STRUCTURE_DUPLICATE");
        if (entities.Count > (converting ? 4_000_000 : MaxRecords)) throw new McpException("STEP_STRUCTURE_LIMIT");
    }

    internal void AddDefinition(int id, int formation, int context)
    {
        if (definitions.Count == MaxStructureItems) throw new McpException("STEP_STRUCTURE_LIMIT");
        definitions.Add(id, new Definition(formation, context));
    }

    private readonly Dictionary<int, string?> names = [];
    internal void AddUsage(int id, int parent, int child, string? name = null)
    {
        if (usages.Count == MaxStructureItems) throw new McpException("STEP_STRUCTURE_LIMIT");
        usages.Add(new Usage(id, parent, child));
        names.Add(id, name);
    }

    internal string Serialize(string sourceSha256, CancellationToken token)
    {
        var occurrences = Expand(token);
        return JsonSerializer.Serialize(new
        {
            schema = "mm.step-structure/1",
            sourceSha256,
            rootDefinitionId = occurrences[0].DefinitionId,
            definitionCount = definitions.Count,
            usageCount = usages.Count,
            leafCount = occurrences.Count(o => o.Leaf),
            occurrences,
            units = "unknown",
            converterRun = false,
            geometryChecked = false
        }, JsonSerializerOptions.Web);
    }

    internal IReadOnlyList<Occurrence> Expand(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var childrenByDefinition = new Dictionary<int, List<Usage>>(definitions.Count);
        var incoming = new Dictionary<int, int>(definitions.Count);
        foreach (var (id, definition) in definitions)
        {
            token.ThrowIfCancellationRequested();
            if (entities.GetValueOrDefault(definition.Formation) != EntityKind.Formation ||
                entities.GetValueOrDefault(definition.Context) != EntityKind.Context)
                throw new McpException("STEP_STRUCTURE_REFERENCE");
            childrenByDefinition.Add(id, []);
            incoming.Add(id, 0);
        }

        foreach (Usage usage in usages)
        {
            token.ThrowIfCancellationRequested();
            if (!childrenByDefinition.TryGetValue(usage.Parent, out var children) ||
                !incoming.TryGetValue(usage.Child, out int degree))
                throw new McpException("STEP_STRUCTURE_REFERENCE");
            children.Add(usage);
            incoming[usage.Child] = degree + 1;
        }

        var ready = new Queue<int>();
        foreach (var (id, degree) in incoming)
            if (degree == 0) ready.Enqueue(id);

        int rootCount = ready.Count;
        ready.TryPeek(out int root);
        int visited = 0;
        while (ready.TryDequeue(out int id))
        {
            token.ThrowIfCancellationRequested();
            visited++;
            foreach (Usage usage in childrenByDefinition[id])
                if (--incoming[usage.Child] == 0) ready.Enqueue(usage.Child);
        }

        if (visited != definitions.Count) throw new McpException("STEP_STRUCTURE_CYCLE");
        if (rootCount != 1) throw new McpException("STEP_STRUCTURE_ROOT");

        var occurrences = new List<Occurrence>();
        var path = new int[MaxDepth];
        Visit(root, 0);
        return occurrences;

        void Visit(int id, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (occurrences.Count == MaxStructureItems) throw new McpException("STEP_STRUCTURE_LIMIT");

            var children = childrenByDefinition[id];
            bool leaf = children.Count == 0;
            occurrences.Add(new Occurrence(path[..depth], id, leaf) { Name = depth == 0 ? "Assembly" : names[path[depth-1]] });

            foreach (Usage usage in children)
            {
                if (depth == MaxDepth) throw new McpException("STEP_STRUCTURE_LIMIT");
                path[depth] = usage.Id;
                Visit(usage.Child, depth + 1);
            }
        }
    }

    private readonly record struct Definition(int Formation, int Context);
    private readonly record struct Usage(int Id, int Parent, int Child);
    internal sealed record Occurrence(int[] Path, int DefinitionId, bool Leaf)
    {
        internal string? Name { get; init; }
    }
}
