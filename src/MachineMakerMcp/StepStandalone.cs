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
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public StepAppearance? Appearance { get; set; }
        public List<Entry> Items { get; } = [];
    }

    internal static void Export(byte[] input, string output, bool splitBodies = false, string? sourceDirectory = null)
    {
        // Avoid allocating an entire faceted graph for ordinary analytic/spline BREP files.
        var text = input.AsSpan();
        bool containsSheets = text.IndexOf("FACE_BASED_SURFACE_MODEL"u8) >= 0 ||
            text.IndexOf("OPEN_SHELL"u8) >= 0;
        if (containsSheets && !BrepAvailable) throw new McpException("STEP_GEOMETRY_UNAVAILABLE");
        if (BrepAvailable && (containsSheets ||
            text.IndexOf("FACETED_BREP"u8) < 0 && text.IndexOf("POLY_LOOP"u8) < 0))
        {
            RunKernel(output, splitBodies, sourceDirectory);
            return;
        }
        StepFacets.Result geometry;
        try { geometry = StepPart21.ReadFacets(input, default, polygons: true); }
        catch (McpException) when (BrepAvailable)
        {
            RunKernel(output, splitBodies, sourceDirectory);
            return;
        }
        if (geometry.Parts.Count is < 1 or > StepWorker.ModelLimit) throw new McpException("STEP_FACET_LIMIT");
        var styles = BrepAvailable && (input.AsSpan().IndexOf("STYLED_ITEM"u8) >= 0 ||
            input.AsSpan().IndexOf("PROPERTY_DEFINITION_REPRESENTATION"u8) >= 0)
            ? RunKernel(output, false, sourceDirectory, appearanceOnly: true) : null;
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
            var look = styles == null ? null : new StepStyles.Model(styles, part.Triangles.Length, Array.ConvertAll(node.Path, id => (ulong)id));
            if (look != null)
            {
                for (int j = 0; j < part.Triangles.Length; j++)
                    look.Add(j, (ulong)part.Triangles[j].FaceId, (ulong)part.SolidId, (ulong)part.DefinitionId);
                item.Appearance = look.Finish();
            }
            byte[] bytes = StepFacetImage.Encode(part, default, colors: look?.Colors);
            if (bytes.Length > StepWorker.ImageLimit || (total += bytes.Length) > StepWorker.TotalImageLimit)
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

    private static StepStyles? RunKernel(string output, bool splitBodies, string? sourceDirectory, bool appearanceOnly = false)
    {
        var info = new ProcessStartInfo(Module)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = sourceDirectory ?? Environment.CurrentDirectory
        };
        if (appearanceOnly) info.ArgumentList.Add("--appearance");
        else if (splitBodies) info.ArgumentList.Add("--split-bodies");
        using var module = Process.Start(info) ?? throw new McpException("STEP_GEOMETRY_START");
        var errors = module.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            using var stream = new BinaryReader(new BufferedStream(module.StandardOutput.BaseStream, 128 * 1024));
            Directory.CreateDirectory(output);
            uint format = appearanceOnly ? 0 : stream.ReadUInt32();
            if (!appearanceOnly && format is not (0x32534d4d or 0x33534d4d)) throw new InvalidDataException();
            var styles = StepStyles.Read(stream);
            var root = appearanceOnly ? null : Decode(stream, output, styles, format == 0x33534d4d);
            if (appearanceOnly && stream.BaseStream.ReadByte() != -1) throw new InvalidDataException();
            module.WaitForExit();
            errors.GetAwaiter().GetResult();
            if (module.ExitCode != 0) throw new McpException("STEP_GEOMETRY_UNSUPPORTED");
            if (appearanceOnly) return styles;
            using var tree = new FileStream(Path.Combine(output, "pair.step.JSON"), FileMode.CreateNew);
            JsonSerializer.Serialize(tree, root, new JsonSerializerOptions { MaxDepth = 96 });
            return null;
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

    private static Entry Decode(BinaryReader reader, string output, StepStyles styles, bool hasScopes)
    {

        int count = reader.ReadInt32();
        if (count is < 1 or > StepWorker.ModelLimit) throw new McpException("STEP_GEOMETRY_COUNT");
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
                    if (++nodes > StepWorker.NodeLimit) throw new McpException("STEP_GEOMETRY_COUNT");
                    item = new Entry(names[j]);
                    parent.Items.Add(item);
                }
                parent = item;
            }
            int scopeCount = hasScopes ? reader.ReadInt32() : 0;
            if (scopeCount is < 0 or > 32) throw new InvalidDataException();
            var scopes = new ulong[scopeCount];
            for (int scope = 0; scope < scopes.Length; scope++) scopes[scope] = reader.ReadUInt64();
            int size = reader.ReadInt32();
            if (size is < 1 or > StepWorker.TriangleLimit || total + 240L + 52L * size > StepWorker.TotalImageLimit)
                throw new McpException("STEP_GEOMETRY_LIMIT");
            var look = new StepStyles.Model(styles, size, scopes);
            var bytes = StepFacetImage.EncodeKernel(reader, size, look);
            parent.Appearance = look.Finish();
            if (bytes.Count > StepWorker.ImageLimit || (total += bytes.Count) > StepWorker.TotalImageLimit)
                throw new McpException("STEP_GEOMETRY_LIMIT");
            parent.Model = Guid.NewGuid().ToString("N") + ".OSD";
            using var file = new FileStream(Path.Combine(output, parent.Model), FileMode.CreateNew);
            file.Write(bytes.AsSpan());
        }
        if (reader.BaseStream.ReadByte() != -1) throw new InvalidDataException();
        return root;
    }
}
