using System.ComponentModel;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "recover_graph_project", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Заново собрать один механизм из резервного определения в AdditionalData графа .mma/.mmm MCP, даже если удалены вложения MCP/. Передайте editorAxes=['B1','B2'] для переноса изменений выбранных осей из сохранённого графа. Без списка восстанавливаются исходные настройки. Возвращает новый проект. Посторонние изменения структуры, размещение в ячейке и изменения иных механизмов не переносятся.")]
    public static async Task<string> RecoverGraphProject(string path, string sourceSha256, CancellationToken cancellationToken,
        string[]? editorAxes = null, int index = 0, bool? generateCh = null)
    {
        if (string.IsNullOrWhiteSpace(sourceSha256)) throw new ModelContextProtocol.McpException("MMA_DIGEST_MISMATCH");
        var (data, _) = await AssemblyArchive.NativeLoad(path, sourceSha256, cancellationToken);
        return await data.RecoverGraphProject(index, editorAxes ?? [], generateCh, cancellationToken);
    }
}

internal sealed partial class AssemblyArchive
{
    // This is an MCP record in the existing List<string> key/value collection.
    // MM19's SubMachine contract itself has no rotary assignments for the 5x row.
    private const string RecipeKey = "MachineMakerMcp.Recipe1.";
    private const int ChunkSize = 3072;
    private const int RecipeLimit = 20 * MiB;
    private static bool IsGraphRecipe(XElement e) => e.Name == PrimitiveArrays + "string" &&
        e.Parent?.Name.LocalName == "AdditionalData" && !e.HasElements && e.Value.StartsWith(RecipeKey, StringComparison.Ordinal);

    private static int[] WriteGraphRecipes(ArchiveGraph.Built built, XElement[] owners)
    {
        var saved = new List<int>();
        var refs = Objects(built.Root);
        long total = 0;
        foreach (var (ordinal, source) in built.Sources)
        {
            var owner = Resolve(owners[ordinal], refs);
            if (Child(owner, "AdditionalData") is not { } bag || ChannelNil(bag) ||
                TypeName(owner) is not ("MillingMachine" or "LatheMillingMachine" or "SwissType2FBMachine"))
                continue;
            // Do not change the normal compact form of an unadorned graph.
            if (source.SchemeOnly.Length == 0 && !source.SplitSwissGraph && !source.ExactMotion &&
                source.CompiledScheme == null && source.FixedPose == null) continue;
            var envelope = JsonNode.Parse(source.Encode("", ""))!.AsObject();
            envelope.Remove("descriptionSha256");
            envelope.Remove("modelSetSha256");
            envelope.Remove("schemeSha256");
            envelope["includeScheme"] = source.CompiledScheme != null;
            envelope["schema"] = "mm.graph-recipe/1";
            envelope["owner"] = RequiredGuid(Child(owner, "GUID"));
            envelope["ownerType"] = TypeName(owner);
            envelope["axes"] = GraphAxisState(owner, refs);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope);
            if (bytes.Length > RecipeLimit) throw Error("GRAPH_RECIPE_SIZE");
            using var stream = new MemoryStream();
            using (var zip = new BrotliStream(stream, CompressionLevel.Fastest, true)) zip.Write(bytes);
            byte[] data = stream.ToArray();
            if ((total += data.Length) > RecipeLimit) throw Error("GRAPH_RECIPE_SIZE");
            bag.Elements().Where(IsGraphRecipe).Remove();
            bag.Add(new XElement(PrimitiveArrays + "string", RecipeKey + "Digest=" + Hash(data)));
            for (int i = 0; i < data.Length; i += ChunkSize)
                bag.Add(new XElement(PrimitiveArrays + "string",
                    RecipeKey + (i / ChunkSize).ToString("D5", System.Globalization.CultureInfo.InvariantCulture) + "=" +
                    Convert.ToBase64String(data, i, Math.Min(ChunkSize, data.Length - i))));
            saved.Add(ordinal);
        }
        return saved.ToArray();
    }

    private static JsonObject GraphAxisState(XElement owner, Dictionary<string, XElement> ids)
    {
        var axes = new JsonObject();
        var ambiguous = new HashSet<string>();
        foreach (var part in Child(owner, "Nodes")!.Elements().Select(n => Resolve(n, ids)))
        {
            if (ArchiveAxis(part, ids) is not { } axis || Child(axis, "Address")?.Value is not { Length: > 0 } address)
                continue;
            if (axes.ContainsKey(address)) { ambiguous.Add(address); continue; }
            var links = new List<XElement>();
            foreach (var port in Child(part, "ConnectionPlaces")?.Elements() ?? [])
            {
                var socket = Resolve(port, ids);
                if (Child(socket, "Connection") is not { } connection) continue;
                var joint = Resolve(connection, ids);
                if (Child(joint, "Child") is { } child && Resolve(child, ids) == socket) links.Add(joint);
            }
            if (links is not [var link] || Child(link, "Parent") is not { } parent ||
                Child(Resolve(parent, ids), "Owner") is not { } parentOwner) continue;
            var values = new JsonObject();
            foreach (var (key, member) in new[] { ("min","Min"), ("max","Max"), ("design","DesignTimeValue"), ("home","Home") })
                if (Child(link, member) is { } n) values[key] = (double)n;
            if (Child(axis, "Increment") is { } incr) values["increment"] = (double)incr;
            if (Child(axis, "HasBrake") is { } brake) values["hasBrake"] = (bool)brake;
            if (Child(axis, "Control") is { } control) values["control"] = control.Value == "Continues" ? "CNC" : control.Value;
            axes.Add(address, new JsonObject
            {
                ["identity"] = JsonSerializer.SerializeToNode(new
                {
                    guid = Child(part,"GUID")?.Value, parent = Child(Resolve(parentOwner, ids),"GUID")?.Value,
                    kind = TypeName(link), channel = (int?)Child(axis,"Channel"), scale = (double?)Child(axis,"Scale"),
                    inverted = (bool?)Child(link,"IsInverted"), limited = (bool?)Child(link,"IsLimitsEnabled")
                }),
                ["values"] = values
            });
        }
        foreach (var key in ambiguous) axes.Remove(key);
        return axes;
    }

    internal async Task<string> RecoverGraphProject(int index, string[] addresses, bool? generateCh, CancellationToken token)
    {
        if (addresses.Length > 64 || addresses.Any(string.IsNullOrWhiteSpace) ||
            addresses.Distinct(StringComparer.OrdinalIgnoreCase).Count() != addresses.Length) throw Error("GRAPH_AXES");
        var refs = Objects(xml.Root!);
        XElement[] owners = mechanism ? [xml.Root!] : Child(xml.Root, "Mechanisms")!.Elements().ToArray();
        if ((uint)index >= (uint)owners.Length) throw Error("MECHANISM_INDEX");
        var owner = Resolve(owners[index], refs);
        var lines = Child(owner, "AdditionalData")?.Elements().Where(IsGraphRecipe).Select(e => e.Value)
            .OrderBy(v => v, StringComparer.Ordinal).ToArray();
        if (lines == null || lines.Length < 2) throw Error("GRAPH_RECIPE_MISSING");
        if (lines.Length > 2 + RecipeLimit / ChunkSize) throw Error("GRAPH_RECIPE_SIZE");
        ArchiveSource source;
        var changes = new JsonObject();
        try
        {
            using var encoded = new MemoryStream();
            for (int i = 0; i < lines.Length - 1; i++)
            {
                token.ThrowIfCancellationRequested();
                string key = RecipeKey + i.ToString("D5", System.Globalization.CultureInfo.InvariantCulture) + "=";
                if (!lines[i].StartsWith(key, StringComparison.Ordinal) || lines[i].Length > key.Length + ChunkSize * 4 / 3)
                    throw Error("GRAPH_RECIPE_SECTION");
                encoded.Write(Convert.FromBase64String(lines[i][key.Length..]));
            }
            if (lines[^1] != RecipeKey + "Digest=" + Hash(encoded.ToArray())) throw Error("GRAPH_RECIPE_DIGEST");
            encoded.Position = 0;
            using var reader = new BrotliStream(encoded, CompressionMode.Decompress);
            using var unpacked = new MemoryStream();
            byte[] buffer = new byte[32768];
            int read;
            while ((read = reader.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                if (unpacked.Length + read > RecipeLimit) throw Error("GRAPH_RECIPE_SIZE");
                unpacked.Write(buffer, 0, read);
            }
            var recipe = ReadJson(unpacked.ToArray());
            if ((string?)recipe["schema"] != "mm.graph-recipe/1" || (string?)recipe["ownerType"] != TypeName(owner) ||
                (string?)recipe["owner"] != RequiredGuid(Child(owner, "GUID"))) throw Error("GRAPH_RECIPE_IDENTITY");
            source = ArchiveSource.ParseRecipe(recipe, null, index);
            source.RecoveredIncludeScheme = recipe["includeScheme"]?.GetValue<bool>() ?? throw Error("GRAPH_RECIPE_INVALID");
            if (addresses.Length > 0)
            {
                var present = GraphAxisState(owner, refs);
                foreach (string address in addresses)
                {
                    if (recipe["axes"]?[address] is not JsonObject before || present[address] is not JsonObject after ||
                        !JsonNode.DeepEquals(before["identity"], after["identity"])) throw Error("GRAPH_AXIS_IDENTITY: " + address);
                    var updates = new JsonObject();
                    foreach (var (key, value) in after["values"]!.AsObject())
                        if (!JsonNode.DeepEquals(value, before["values"]?[key])) updates.Add(key, value!.DeepClone());
                    if (updates.Count > 0) changes.Add(address, updates);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException or
            JsonException or FormatException or ArgumentException or NullReferenceException or OverflowException)
        { throw Error("GRAPH_RECIPE_INVALID"); }
        var result = await RebuildSource(digest, index, changes.Count == 0 ? null : JsonSerializer.SerializeToElement(changes),
            null, generateCh, token, recovered: source);
        var response = JsonNode.Parse(result)!.AsObject();
        response["graphRecovery"] = new JsonObject
        {
            ["sourceSha256"] = digest, ["mechanismIndex"] = index, ["axisChanges"] = changes,
            ["scope"] = "savedDefinitionAndSelectedAxes", ["otherEditorChangesImported"] = false
        };
        return response.ToJsonString();
    }
}
