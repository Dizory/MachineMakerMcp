using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class StepFacetPackage
{
    internal sealed record Entry(int[] Path, string NodeId, int DefinitionId, string? Model);
    internal sealed record Result(byte[] Bytes, Entry[] Nodes);

    private sealed record Node(string Id, string? Parent, string? Name, string? Model);
    private sealed record Asset(string Path, string Sha256, string Ch);

    internal static Result Build(IReadOnlyList<StepStructure.Occurrence> occurrences,
        IReadOnlyList<StepSession.FacetFile> files, string sourceSha256, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (occurrences.Count == 0) throw new McpException("STEP_OUTPUT_INVALID");

        var entries = new Entry[occurrences.Count];
        var nodes = new Node[occurrences.Count];
        var models = new Asset[files.Count];
        var ancestors = new List<(Entry Entry, int NextChild)>();
        int fileIndex = 0;
        for (int i = 0; i < occurrences.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var occurrence = occurrences[i];
            int depth = occurrence.Path.Length;
            if ((depth == 0) != (i == 0) || depth > ancestors.Count)
                throw new McpException("STEP_OUTPUT_INVALID");

            ancestors.RemoveRange(depth, ancestors.Count - depth);
            string? parentId = null;
            string id = "";
            if (depth > 0)
            {
                var (parent, nextChild) = ancestors[depth - 1];
                if (!occurrence.Path.AsSpan(0, depth - 1).SequenceEqual(parent.Path) || parent.Model != null)
                    throw new McpException("STEP_OUTPUT_INVALID");
                parentId = parent.NodeId;
                id = FormattableString.Invariant($"{parentId}/Items/{nextChild}");
                ancestors[depth - 1] = (parent, nextChild + 1);
            }

            string? model = null;
            if (occurrence.Leaf)
            {
                if (fileIndex == files.Count) throw new McpException("STEP_OUTPUT_INVALID");
                var file = files[fileIndex];
                if (file.DefinitionId != occurrence.DefinitionId ||
                    !file.Path.AsSpan().SequenceEqual(occurrence.Path) ||
                    file.File != FormattableString.Invariant($"part-{fileIndex + 1:D4}.osd"))
                    throw new McpException("STEP_OUTPUT_INVALID");
                model = file.File;
                models[fileIndex++] = new(model, file.Sha256, "not_requested");
            }

            var entry = new Entry(occurrence.Path, id, occurrence.DefinitionId, model);
            entries[i] = entry;
            nodes[i] = new(id, parentId, i == 0 ? sourceSha256 : null, model);
            ancestors.Add((entry, 0));
        }

        if (fileIndex != files.Count) throw new McpException("STEP_OUTPUT_INVALID");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "mm.assembly/1",
            units = "mm",
            nodes,
            models,
            diagnostics = Array.Empty<object>()
        }, JsonSerializerOptions.Web);
        token.ThrowIfCancellationRequested();
        AssemblyTools.ValidateGeneratedManifest(bytes);
        return new(bytes, entries);
    }
}
