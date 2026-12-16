using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Each leaf has its assembly placement baked into the mesh. Repeated occurrences
// intentionally receive separate OSD files, even if they reuse a STEP definition.
internal static class StepStandalone
{
    private sealed class Entry(string? name)
    {
        public string Name { get; } = name ?? "";
        public string? Model { get; set; }
        public List<Entry> Items { get; } = [];
    }

    internal static void Export(byte[] input, string output, bool splitBodies = false)
    {
        StepFacets.Result geometry;
        try { geometry = StepPart21.ReadFacets(input, default); }
        catch (McpException) when (BrepAvailable)
        {
            ExportBrep(output, splitBodies);
            return;
        }
        if (geometry.Parts.Count is < 1 or > 256) throw new McpException("STEP_FACET_LIMIT");
        var stack = new List<Entry>();
        int index = 0;
        long total = 0;
        Directory.CreateDirectory(output);
        foreach (var node in geometry.Occurrences)
        {
            int depth = node.Path.Length;
            var item = new Entry(node.Name);
            if (depth > stack.Count || depth == 0 && stack.Count != 0) throw new InvalidDataException();
            stack.RemoveRange(depth, stack.Count - depth);
            if (depth > 0) stack[^1].Items.Add(item);
            stack.Add(item);
            if (!node.Leaf) continue;
            var part = geometry.Parts[index++];
            if (!node.Path.SequenceEqual(part.Path) || part.DefinitionId != node.DefinitionId)
                throw new InvalidDataException();
            byte[] bytes = StepFacetImage.Encode(part, default);
            if (bytes.Length > StepWorker.ImageLimit || (total += bytes.Length) > 256L * 1024 * 1024)
                throw new McpException("STEP_FACET_LIMIT");
            item.Model = Guid.NewGuid().ToString("N") + ".OSD";
            using var file = new FileStream(Path.Combine(output, item.Model), FileMode.CreateNew);
            file.Write(bytes);
        }
        if (index != geometry.Parts.Count) throw new InvalidDataException();
        using var tree = new FileStream(Path.Combine(output, "pair.step.JSON"), FileMode.CreateNew);
        JsonSerializer.Serialize(tree, stack[0], new JsonSerializerOptions { MaxDepth = 96 });
    }

    internal static bool BrepAvailable => File.Exists(Module);
    private static string Module => Path.Combine(AppContext.BaseDirectory, "mm-step-geometry.exe");

    private static void ExportBrep(string output, bool splitBodies)
    {
        var info = new ProcessStartInfo(Module)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Environment.CurrentDirectory
        };
        if (splitBodies) info.ArgumentList.Add("--split-bodies");
        using var module = Process.Start(info) ?? throw new McpException("STEP_GEOMETRY_START");
        var errors = module.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            using var stream = new BinaryReader(module.StandardOutput.BaseStream);
            Directory.CreateDirectory(output);
            var root = Decode(stream, output);
            module.WaitForExit();
            errors.GetAwaiter().GetResult();
            if (module.ExitCode != 0) throw new McpException("STEP_GEOMETRY_UNSUPPORTED");
            using var tree = new FileStream(Path.Combine(output, "pair.step.JSON"), FileMode.CreateNew);
            JsonSerializer.Serialize(tree, root, new JsonSerializerOptions { MaxDepth = 96 });
        }
        catch (EndOfStreamException) { throw new McpException("STEP_GEOMETRY_UNSUPPORTED"); }
        finally
        {
            if (!module.HasExited)
            {
                try { module.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (module.HasExited) { }
                module.WaitForExit();
            }
        }
    }

    private static Entry Decode(BinaryReader reader, string output)
    {
        if (reader.ReadUInt32() != 0x31534d4d) throw new InvalidDataException();
        int count = reader.ReadInt32();
        if (count is < 1 or > 256) throw new McpException("STEP_GEOMETRY_COUNT");
        var root = new Entry("Assembly");
        long total = 0;
        int nodes = 1;
        for (int i = 0; i < count; i++)
        {
            int length = reader.ReadInt32();
            if (length is < 2 or > 8192) throw new InvalidDataException();
            var names = JsonSerializer.Deserialize<string[]>(reader.ReadBytes(length));
            if (names == null || names.Length is < 1 or > 32 || names.Any(n => n == null || n.Length > 512))
                throw new McpException("STEP_GEOMETRY_PATH");
            var parent = root;
            for (int j = 0; j < names.Length; j++)
            {
                // Preserve repeated leaves. Only common non-leaf prefixes share an entry.
                var item = j == names.Length - 1 ? null :
                    parent.Items.FirstOrDefault(e => e.Model == null && e.Name == names[j]);
                if (item == null)
                {
                    if (++nodes > 4096) throw new McpException("STEP_GEOMETRY_COUNT");
                    item = new Entry(names[j]);
                    parent.Items.Add(item);
                }
                parent = item;
            }
            int size = reader.ReadInt32();
            if (size is < 1 or > 300000 || (total += 240L + 52L * size) > 256L * 1024 * 1024)
                throw new McpException("STEP_GEOMETRY_LIMIT");
            var faces = new StepFacets.Triangle[size];
            for (int f = 0; f < size; f++)
            {
                var points = new double[3][];
                for (int v = 0; v < 3; v++) points[v] = [reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble()];
                faces[f] = new(f, [], points);
            }
            byte[] bytes = StepFacetImage.Encode(new([], i, i, faces), default);
            parent.Model = Guid.NewGuid().ToString("N") + ".OSD";
            using var file = new FileStream(Path.Combine(output, parent.Model), FileMode.CreateNew);
            file.Write(bytes);
        }
        if (reader.BaseStream.ReadByte() != -1) throw new InvalidDataException();
        return root;
    }
}
