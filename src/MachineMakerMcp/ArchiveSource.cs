using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "reopen_archive_definition", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Восстановить исходное definition из .mma/.mmm MCP по SHA-256 и индексу механизма с нуля. Возвращает исходные параметры и OSD в новой папке. Изменённый граф отклоняется. Для внешних архивов используйте inspect_mma_project или reopen_mmm_mechanism.")]
    public static async Task<string> ReopenArchiveDefinition(string path, string sourceSha256, CancellationToken cancellationToken,
        int index = 0)
    {
        bool mechanism = string.Equals(Path.GetExtension(path), ".mmm", StringComparison.OrdinalIgnoreCase);
        return (await AssemblyArchive.Load(path, cancellationToken, mechanism)).RestoreDefinition(sourceSha256, index, cancellationToken);
    }
}

// This is an authoring snapshot, separate from the editor's runtime data contract.
// Bind by content so remapping an asset to Images\m1-0001.osd cannot break a reference.
internal sealed class ArchiveSource
{
    private const int Limit = 16 * 1024 * 1024;
    internal static string Entry(int index) => $"MCP/definition-{index:D4}.json";
    internal static string SchemeEntry(int index) => $"MCP/scheme-{index:D4}.xml";
    internal byte[]? CompiledScheme { get; set; }
    internal JsonElement? Draft { get; set; }
    internal JsonElement? FixedPose { get; set; }
    internal bool ExactMotion { get; set; }
    internal bool SplitSwissGraph { get; set; }
    internal bool? RecoveredIncludeScheme { get; set; }
    internal ArchiveClosureSetup? ClosedMotion { get; set; }
    internal JsonElement? CoupledDrives { get; set; }
    internal sealed record Driver(string Address, string Slide, string DriverId);
    internal Driver[] RotaryDrivers { get; set; } = [];
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static McpException Error(string code = "INVALID") => new("MMA_SOURCE_" + code);
    private readonly JsonObject definition;
    internal JsonElement? AuthoredMachineSettings => definition["machineSettings"] is { } settings
        ? JsonSerializer.SerializeToElement(settings) : null;
    private readonly Dictionary<string, JsonObject> images = new(StringComparer.Ordinal);
    private readonly JsonObject bindings = [];
    internal string[] SchemeOnly { get; set; } = [];
    internal HashSet<string> OriginalModelHashes() => bindings.Select(pair =>
        pair.Value?["assetSha256"]?.GetValue<string>() ?? throw Error("BINDING")).ToHashSet(StringComparer.Ordinal);
    internal string? ToolChangeMode => definition["toolChange"] is JsonObject change &&
        change["mode"] is JsonValue mode && mode.TryGetValue<string>(out var value) &&
        value is "Auto" or "Anyway" or "DoNotUse" ? value : null;

    internal ArchiveSource(JsonElement input) : this(JsonNode.Parse(input.GetRawText())!.AsObject(), true) { }

    private ArchiveSource(JsonObject input, bool writing)
    {
        definition = input;
        if (input["nodes"] is JsonArray nodes)
            foreach (var node in nodes)
                if (node?["image"] is JsonObject image) Add(node["id"]!.GetValue<string>(), image);
        if (input["images"] is JsonObject swiss)
            foreach (var (id, value) in swiss) Add(id, value!.AsObject());
        if (images.Count > 512 || input.ContainsKey("template")) throw Error();
        Check(input);

        void Add(string id, JsonObject image)
        {
            if (writing) image.Remove("path");
            if (!images.TryAdd(id, image)) throw Error();
        }

        // Do not embed local file references or accept them from an untrusted ZIP.
        static void Check(JsonNode? value)
        {
            if (value is JsonObject map)
                foreach (var (key, child) in map)
                {
                    if (key == "path" && child is JsonValue prop && prop.TryGetValue<string>(out string? path) &&
                        Path.IsPathRooted(path)) throw Error("PATH");
                    Check(child);
                }
            if (value is JsonArray array) foreach (var child in array) Check(child);
        }
    }

    internal void Bind(string id, byte[] original, byte[] archived, CancellationToken token)
    {
        var binding = new JsonObject { ["assetSha256"] = Digest(archived) };
        if (!ReferenceEquals(original, archived))
            binding["matrix"] = JsonSerializer.SerializeToNode(OsdExchange.Read(original, token, out _).matrixRowMajor);
        bindings.Add(id, binding);
    }

    internal void BindClone(string id, string donor)
    {
        if (images.ContainsKey(id)) bindings.Add(id, bindings[donor]!.DeepClone());
    }

    internal static string ModelSet(Dictionary<string, byte[]> files) =>
        Digest(JsonSerializer.SerializeToUtf8Bytes(files.Where(pair => pair.Key.EndsWith(".osd", StringComparison.OrdinalIgnoreCase))
            .Select(pair => new { name = pair.Key.Replace('\\', '/'), sha256 = Digest(pair.Value) })
            .OrderBy(item => item.name, StringComparer.Ordinal)));

    internal byte[] Encode(string descriptionSha256, string modelSetSha256)
    {
        if (images.Count != bindings.Count || images.Keys.Any(k => !bindings.ContainsKey(k))) throw Error("BINDING");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "mm.definition/1", descriptionSha256, modelSetSha256, definition, bindings, schemeOnly = SchemeOnly,
            schemeSha256 = CompiledScheme == null ? null : Digest(CompiledScheme), fixedPose = FixedPose,
            rotaryDrivers = RotaryDrivers, exactMotion = ExactMotion, splitSwissGraph = SplitSwissGraph,
            closedMotion = ClosedMotion, coupledDrives = CoupledDrives
        });
        return bytes.Length <= Limit ? bytes : throw Error("SIZE");
    }

    internal static ArchiveSource Decode(byte[] data, byte[] description, Dictionary<string, byte[]> files, int index)
    {
        if (data.Length > Limit) throw Error("SIZE");
        var envelope = JsonNode.Parse(data, documentOptions: new() { AllowDuplicateProperties = false })!.AsObject();
        if (envelope["schema"]?.GetValue<string>() != "mm.definition/1") throw Error("VERSION");
        if (envelope["descriptionSha256"]?.GetValue<string>() != Digest(description)) throw Error("STALE");
        if (envelope["modelSetSha256"] is { } expected && expected.GetValue<string>() != ModelSet(files))
            throw Error("ASSET_CHANGED");
        return ParseRecipe(envelope, files, index);
    }

    internal static ArchiveSource ParseRecipe(JsonObject envelope, Dictionary<string, byte[]>? files, int index)
    {
        var source = new ArchiveSource(envelope["definition"]!.AsObject(), false)
        {
            SchemeOnly = envelope["schemeOnly"]!.Deserialize<string[]>() ?? throw Error(),
            FixedPose = envelope["fixedPose"]?.Deserialize<JsonElement>(),
            ExactMotion = envelope["exactMotion"]?.GetValue<bool>() ?? false,
            SplitSwissGraph = envelope["splitSwissGraph"]?.GetValue<bool>() ?? false,
            ClosedMotion = envelope["closedMotion"]?.Deserialize<ArchiveClosureSetup>(),
            CoupledDrives = envelope["coupledDrives"]?.Deserialize<JsonElement>(),
            RotaryDrivers = envelope["rotaryDrivers"]?.Deserialize<Driver[]>() ?? []
        };
        if (source.RotaryDrivers.Length > 512 || source.RotaryDrivers.Any(d => d == null ||
            string.IsNullOrEmpty(d.Address) || string.IsNullOrEmpty(d.Slide) || string.IsNullOrEmpty(d.DriverId)) ||
            source.RotaryDrivers.Length > 0 && source.FixedPose.HasValue) throw Error("ROTARY_DRIVER");
        if (files != null && envelope["schemeSha256"] is { } hash)
        {
            if (!files.TryGetValue(SchemeEntry(index), out var scheme) || hash.GetValue<string>() != Digest(scheme))
                throw Error("SCHEME_CHANGED");
            source.CompiledScheme = scheme;
        }
        else if (files != null && (source.FixedPose.HasValue && !source.ExactMotion || source.RotaryDrivers.Length > 0)) throw Error("SCHEME_MISSING");
        if (source.ExactMotion && source.FixedPose is not { ValueKind: JsonValueKind.Object }) throw Error("EXACT_MOTION");
        if (source.CoupledDrives is { } laws && (laws.ValueKind != JsonValueKind.Array ||
            laws.GetArrayLength() is < 1 or > 32 || source.ClosedMotion != null || source.SplitSwissGraph ||
            source.definition["nodes"] is not JsonArray || source.definition["robotClass"] != null))
            throw Error("COUPLED_DRIVES");
        if (source.ClosedMotion != null && (!source.ExactMotion || source.SplitSwissGraph ||
            source.ClosedMotion.Closures == null || source.ClosedMotion.Axes == null)) throw Error("CLOSED_MOTION");
        var bindings = envelope["bindings"]!.AsObject();
        if (bindings.Count != source.images.Count) throw Error("BINDING");
        foreach (var (id, image) in source.images)
        {
            if (image.ContainsKey("path") || bindings[id] is not JsonObject record) throw Error("BINDING");
            source.bindings[id] = record.DeepClone();
        }
        return source;
    }

    internal KinematicTree PreviewTree()
    {
        // ForPreview only parses image metadata. Never open a path from the archive.
        foreach (var image in images.Values) image["path"] = "placeholder.osd";
        try
        {
            var input = JsonSerializer.SerializeToElement(definition);
            return KinematicTree.ForPreview(CompiledScheme != null ? ArchiveGraph.ExportDefinition(input, out _) :
                KinematicRobotLayout.DrivenFromArchive(ArchiveGraph.SchemeInput(input, out _)));
        }
        finally { foreach (var image in images.Values) image.Remove("path"); }
    }

    internal bool IsDeltaRobot => definition["robotClass"] is JsonValue value && value.TryGetValue<string>(out string? type) && type == "Delta";

    internal JsonElement Extract(IEnumerable<byte[]> models, StepImageDirectory folder, CancellationToken token)
    {
        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (byte[] bytes in models)
        {
            token.ThrowIfCancellationRequested();
            assets.TryAdd(Digest(bytes), bytes);
        }
        long budget = 480L * 1024 * 1024;
        int sequence = 0;
        var written = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, image) in images)
        {
            token.ThrowIfCancellationRequested();
            var binding = bindings[id]!.AsObject();
            if (!assets.TryGetValue(binding["assetSha256"]!.GetValue<string>(), out var data)) throw Error("ASSET_CHANGED");
            string expected = image["sha256"]!.GetValue<string>().ToLowerInvariant();
            if (!written.TryGetValue(expected, out string? file))
            {
                if ((budget -= data.Length) < 0) throw Error("SIZE");
                if (binding["matrix"] is JsonArray matrix)
                {
                    if (matrix.Count != 16) throw Error("MATRIX");
                    data = OsdRigid.SetPose(data, matrix.Deserialize<double[]>()!, token);
                }
                var osd = OsdExchange.Read(data, token, out _);
                if (osd.metadataOnly && image["allowEmptyAxis"]?.GetValue<bool>() != true) throw Error("EMPTY_OSD");
                if (Digest(data) != expected) throw Error("ASSET_DIGEST");
                file = $"part-{++sequence:D4}.osd";
                folder.Write(file, data, expected);
                written.Add(expected, file);
            }
            image["path"] = Path.Combine(folder.Path, file);
        }
        return JsonSerializer.SerializeToElement(definition);
    }
}

internal sealed partial class AssemblyArchive
{
    private ArchiveSource? CopySource(int index)
    {
        // Optional MCP metadata must never block use of a native graph edited elsewhere.
        if (version != 2) return null;
        try { return ReadSource(index); }
        catch (McpException) { return null; }
    }

    private ArchiveSource? ReadSource(int index)
    {
        if (!files.TryGetValue(ArchiveSource.Entry(index), out var bytes)) return null;
        try { return ArchiveSource.Decode(bytes, files[description], files, index); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException or ArgumentException)
        { throw Error("SOURCE_INVALID"); }
    }

    private ArchiveSource SourceFor(string sha, int index, out int count)
    {
        if (!digest.Equals(sha, StringComparison.OrdinalIgnoreCase)) throw Error("DIGEST_MISMATCH");
        count = mechanism ? 1 : Child(xml.Root, "Mechanisms")!.Elements().Count();
        if (index < 0 || index >= count) throw Error("MECHANISM_INDEX");
        return ReadSource(index) ?? throw Error("SOURCE_MISSING");
    }

    internal string RestoreDefinition(string sha, int index, CancellationToken token)
    {
        var source = SourceFor(sha, index, out int count);
        var folder = StepImageDirectory.CreateKinematicDraft();
        try
        {
            var definition = ExtractSource(source, folder, token);
            if (source.IsDeltaRobot)
            {
                var tree = KinematicTree.ForPreview(ArchiveGraph.SchemeInput(definition, out _));
                if (!tree.Nodes.Any(node => node.Image != null)) folder.Cleanup();
                return JsonSerializer.Serialize(new
                {
                    sourceSha256 = digest, index, mechanisms = count, scope = "mechanismDefinition", definition,
                    archiveArguments = new { definition, includeScheme = source.CompiledScheme != null },
                    solverArguments = ArchiveGraph.DeltaArchiveSolverArguments(tree, definition)
                }, Json);
            }
            var draft = KinematicRobotLayout.DrivenFromArchive(ArchiveGraph.SchemeInput(definition, out var subAxial));
            bool explicitSwiss = false;
            if (source.CompiledScheme != null && definition.TryGetProperty("swiss", out _))
                draft = ArchiveGraph.ExportDefinition(definition, out explicitSwiss);
            var preview = KinematicTree.ForPreview(draft);
            if (source.CoupledDrives is { } laws)
            {
                _ = new KinematicCoupledDrive.Evaluator(preview, laws, token);
                if (!preview.Nodes.Any(n => n.Image != null)) folder.Cleanup();
                return JsonSerializer.Serialize(new
                {
                    sourceSha256 = digest, index, mechanisms = count, scope = "mechanismDefinition",
                    definition, source.SchemeOnly, source.FixedPose, source.RotaryDrivers, source.ExactMotion,
                    source.CoupledDrives,
                    previewArguments = new { definition, coupledDrives = laws },
                    draftArguments = new { definition, coupledDrives = laws },
                    archiveArguments = new { definition, coupledDrives = laws, includeScheme = source.CompiledScheme != null,
                        archivePose = source.FixedPose, exactMotion = source.ExactMotion, rotaryDriver = source.RotaryDrivers.Length > 0 }
                }, Json);
            }
            var assemblyOnly = new List<string>();
            if (!explicitSwiss && definition.TryGetProperty("swiss", out _) && definition.TryGetProperty("submachines", out _))
                assemblyOnly.Add("submachines");
            if (!explicitSwiss && subAxial) assemblyOnly.Add("swiss.axialSide");
            return JsonSerializer.Serialize(new
            {
                sourceSha256 = digest, index, mechanisms = count, scope = "mechanismDefinition",
                definition, source.SchemeOnly, source.FixedPose, source.RotaryDrivers, source.ExactMotion, source.SplitSwissGraph, source.ClosedMotion,
                archiveProjection = explicitSwiss ? "SwissType2FBMachineToExplicitTree" : null,
                draftArguments = subAxial && !explicitSwiss ? null : new { definition = draft },
                assemblyOnly
            }, Json);
        }
        catch (Exception e) when (e is InvalidOperationException or JsonException or NullReferenceException or InvalidDataException)
        { folder.Cleanup(); throw Error("SOURCE_INVALID"); }
        catch { folder.Cleanup(); throw; }
    }
}
