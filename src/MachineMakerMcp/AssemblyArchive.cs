using System.ComponentModel;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "inspect_mma_project", ReadOnly = true, Idempotent = true),
     Description("Прочитать родной проект ячейки MachineMaker .mma (v1/v2) без извлечения файлов. Поиск filter по пути, типу или значению, страницы offset/limit. Для правки сохранить sha256 и id полей.")]
    public static async Task<string> InspectMmaProject(string path, CancellationToken cancellationToken,
        string? filter = null, int offset = 0, int limit = 100)
    {
        var data = await AssemblyArchive.Load(path, cancellationToken);
        return data.Inspect(filter, offset, limit);
    }

    [McpServerTool(Name = "edit_mma_project", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Записать новую копию .mma. edits=[{id,expected,value}] по inspect_mma_project, expected — исходная строка. replacements=[{entry,path,sha256}] для встроенных OSD/CH. Исходник остаётся на месте.")]
    public static async Task<string> EditMmaProject(string path, string sourceSha256, CancellationToken cancellationToken,
        JsonElement? edits = null, JsonElement? replacements = null, bool regeneratePreview = false)
    {
        var data = await AssemblyArchive.Load(path, cancellationToken);
        return await data.SaveCopy(sourceSha256, edits, replacements, cancellationToken, regeneratePreview);
    }

    [McpServerTool(Name = "extract_mma_assets", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Скопировать выбранные OSD и CH из .mma в новый каталог. Передайте имена из assets[].entry. Имена выходных файлов формируются заново.")]
    public static async Task<string> ExtractMmaAssets(string path, string sourceSha256, string[] entries,
        CancellationToken cancellationToken)
    {
        var archive = await AssemblyArchive.Load(path, cancellationToken);
        return archive.Extract(sourceSha256, entries, cancellationToken);
    }
}

// Read the DataContract as XML. Do not bind arbitrary CLR types or extract any archive path.
internal sealed partial class AssemblyArchive
{
    private const int MiB = 1024 * 1024, ArchiveLimit = 512 * MiB;
    private const string Params = "mechanism_params.json";
    private static readonly XNamespace References = "http://schemas.microsoft.com/2003/10/Serialization/";
    private static readonly XNamespace Instance = "http://www.w3.org/2001/XMLSchema-instance";
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private readonly Dictionary<string, byte[]> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Field> fields = [];
    private readonly XDocument xml;
    private readonly string description, digest;
    private readonly int version;
    private readonly bool mechanism;
    private sealed record Field(string Id, string Path, string? Type, string Kind, XElement Element);
    private static McpException Error(string reason) => new("MMA_" + reason);
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Key(string name) => name.Replace('\\','/');
    private static bool Asset(string name) => name.StartsWith("Images/", StringComparison.OrdinalIgnoreCase)
        && Path.GetExtension(name).ToLowerInvariant() is ".osd" or ".ch";

    internal static async Task<AssemblyArchive> Load(string path, CancellationToken token, bool mechanism = false)
    {
        if (!string.Equals(Path.GetExtension(path), mechanism ? ".mmm" : ".mma", StringComparison.OrdinalIgnoreCase)) throw Error("PATH");
        var bytes = await LocalSnapshot.Read(LocalSnapshot.LocalPath(path,"MMA_PATH"), "MMA", token, ArchiveLimit);
        try { return new(bytes, token, mechanism); }
        catch (Exception e) when (e is IOException or InvalidDataException or XmlException or JsonException or InvalidOperationException)
        { throw Error("INVALID_ARCHIVE"); }
    }

    private AssemblyArchive(byte[] bytes, CancellationToken token, bool mechanism = false)
    {
        this.mechanism = mechanism;
        digest = Hash(bytes);
        using var zip = new ZipArchive(new MemoryStream(bytes, false), ZipArchiveMode.Read);
        if (zip.Entries.Count is 0 or > 8192) throw Error("ENTRY_COUNT");
        long total = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            string key = Key(item.FullName);
            bool folder = key.EndsWith('/');
            string relative = folder ? key[..^1] : key;
            if (relative.Length is 0 or > 1024 || !seen.Add(relative) || folder && item.Length != 0 ||
                (item.ExternalAttributes >> 16 & 0xf000) == 0xa000 || (item.ExternalAttributes & 0x400) != 0)
                throw Error("ENTRY_PATH");
            LocalSnapshot.PathParts("C:\\" + relative, "MMA_ENTRY_PATH");
            if (item.Length > 128 * MiB || (total += item.Length) > ArchiveLimit) throw Error("SIZE");
            using var stream = item.Open();
            byte[] data = new byte[(int)item.Length];
            stream.ReadExactly(data);
            if (stream.ReadByte() != -1) throw Error("SIZE");
            files.Add(item.FullName, data);
        }
        bool one = files.ContainsKey("mechanismDescription.xml"), two = files.ContainsKey("mechanismDescription_v2.xml");
        if (one == two) throw Error("DESCRIPTION");
        version = two ? 2 : 1;
        description = two ? "mechanismDescription_v2.xml" : "mechanismDescription.xml";
        if (files.ContainsKey(mechanism ? "assembly_marker.json" : "mechanism_marker.json")) throw Error("MARKER");
        if (files.TryGetValue(mechanism ? "mechanism_marker.json" : "assembly_marker.json", out var marker) &&
            ReadJson(marker)["serializerVersion"]?.GetValue<int>() != version) throw Error("VERSION");
        if (files.TryGetValue(Params, out var metadata)) _ = ReadJson(metadata);
        xml = ParseDescription(files[description]);
        if (mechanism ? xml.Root?.Name.LocalName != "Mechanism" || !xml.Root.Elements().Any(e => e.Name.LocalName == "Nodes")
                      : xml.Root?.Name.LocalName != "AssemblyData" || !xml.Root.Elements().Any(e => e.Name.LocalName == "Mechanisms"))
            throw Error(mechanism ? "NOT_MECHANISM" : "NOT_ASSEMBLY");
        IndexFields();
    }

    private static XDocument ParseDescription(byte[] data)
    {
        using var reader = XmlReader.Create(new MemoryStream(data, false),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 64 * MiB });
        while (reader.Read()) if (reader.Depth > 160) throw Error("DEPTH");
        using var content = XmlReader.Create(new MemoryStream(data, false),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 64 * MiB });
        return XDocument.Load(content, LoadOptions.PreserveWhitespace);
    }

    private void IndexFields()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var refs = new HashSet<string>(StringComparer.Ordinal);
        // A short XML document can repeat the same ancestor in many display paths.
        // Bound both individual concatenations and the total size retained by the field index.
        int nodes = 0, remainingPathChars = 96 * MiB;
        void Walk(XElement element, string path, string? type)
        {
            if (++nodes > 500000) throw Error("NODE_LIMIT");
            if (element.Attribute(References+"Id") is { } id && !ids.Add(id.Value)) throw Error("DUPLICATE_REFERENCE");
            if (element.Attribute(References+"Ref") is { } reference) { refs.Add(reference.Value); return; }
            if ((string?)element.Attribute(Instance+"nil") is "true" or "1") return;
            type = (string?)element.Attribute(Instance+"type") ?? type;
            if (!element.HasElements)
            {
                if (element.Value.Length <= 2048)
                {
                    if ((remainingPathChars -= path.Length) < 0) throw Error("FIELD_PATH_LIMIT");
                    fields.Add(new("f" + nodes, path, type, Kind(element), element));
                }
                return;
            }
            int ordinal = 0;
            foreach (var child in element.Elements())
            {
                if (path.Length + child.Name.LocalName.Length + 9 > 8192) throw Error("FIELD_PATH_LIMIT");
                Walk(child, path + "/" + child.Name.LocalName + "[" + ordinal++ + "]", type);
            }
        }
        Walk(xml.Root!, xml.Root!.Name.LocalName, null);
        if (!refs.IsSubsetOf(ids)) throw Error("MISSING_REFERENCE");
    }

    private static JsonObject ReadJson(byte[] bytes)
    {
        ReadOnlySpan<byte> slice = bytes;
        if (slice.StartsWith(Encoding.UTF8.Preamble)) slice = slice[Encoding.UTF8.Preamble.Length..];
        return JsonNode.Parse(slice, documentOptions: new() { AllowDuplicateProperties = false }) as JsonObject
            ?? throw Error("METADATA");
    }

    private static string Kind(XElement leaf)
    {
        string name = leaf.Name.LocalName;
        if (leaf.Nodes().Any(x => x is not XText)) return "readOnly";
        if (leaf.Parent?.Name.LocalName=="Matrix" && Child(leaf.Parent.Parent,"Position")!=null)
            return "readOnly";
        if (name == "Value" && leaf.Ancestors().Any(e=>e.Name.LocalName=="Parameters")) return "readOnly";
        if (name is "Name" or "Caption" or "CustomAxisName" or "Description" or "HeavyAxes") return "text";
        if (name == "Control" && leaf.Parent?.Name.LocalName == "AxisParameters") return "axisControl";
        if (name is "Id" or "ID" or "Guid" or "GUID" or "Key" or "Version" or "DataVersion" or "AssemblyVersion" or "IsNameChanged" ||
            name.EndsWith("Id", StringComparison.OrdinalIgnoreCase) || name.Contains("Path") || name.Contains("File"))
            return "readOnly";
        if (leaf.Value is "true" or "false") return "boolean";
        if (name is "Channel" or "Count" or "Order" or "Index" or "Priority") return "integer";
        if (leaf.Parent?.Name.LocalName == "AxisParameters" && name == "Address") return "readOnly";
        return double.TryParse(leaf.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
            && double.IsFinite(v) ? "number" : "readOnly";
    }

    private object Info() => new
    {
        name = Child(xml.Root!, mechanism ? "Caption" : "Name")?.Value,
        mechanismType = mechanism ? TypeName(xml.Root!) : null,
        channelData = mechanism ? null : DescribeArchiveChannels(xml.Root!),
        motionSettings = mechanism ? null : DescribeArchiveMotion(xml.Root!),
        definitionEntries = Enumerable.Range(0, mechanism ? 1 : Math.Min(65, Child(xml.Root, "Mechanisms")!.Elements().Count()))
            .Where(i => files.ContainsKey(ArchiveSource.Entry(i))).ToArray(),
        schemeEntries = Enumerable.Range(0, mechanism ? 1 : Math.Min(65, Child(xml.Root, "Mechanisms")!.Elements().Count()))
            .Where(i => files.ContainsKey(ArchiveSource.SchemeEntry(i))).ToArray(),
        editorWarnings = xml.Root!.DescendantsAndSelf().Any(e => TypeName(e) == "SwissType2FBMachine")
            ? new[] { "MM19_SWISS_RESETS_AXIS_PARAMETERS" } : Array.Empty<string>(),
        mode = xml.Root!.Elements().FirstOrDefault(e => e.Name.LocalName == "Mode")?.Value,
        mechanisms = mechanism ? 1 : xml.Root.Elements().First(e => e.Name.LocalName == "Mechanisms").Elements().Count(),
        serializerVersion = version, handedness = version == 1 ? "left" : "right"
    };

    internal string Inspect(string? filter, int offset, int limit)
    {
        if (offset < 0 || limit is < 1 or > 500 || filter?.Length > 256) throw Error("PAGE");
        bool Match(string? s) => string.IsNullOrEmpty(filter) || s?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true;
        var found = fields.Where(f => Match(f.Path) || Match(f.Type) || Match(f.Element.Value)).ToArray();
        return JsonSerializer.Serialize(new
        {
            schema = mechanism ? "mm.mmm/1" : "mm.mma/1", sha256 = digest, project = Info(), fieldCount = found.Length, offset,
            fields = found.Skip(offset).Take(limit).Select(f => new { f.Id, f.Path, f.Type, f.Kind, value = f.Element.Value }),
            assets = files.Where(p => Asset(Key(p.Key)) && Match(Key(p.Key))).Skip(offset).Take(limit)
                .Select(p => new { entry = Key(p.Key), length = p.Value.Length, sha256 = Hash(p.Value) })
        }, Json);
    }

    private static string Format(Field field, JsonElement value)
    {
        string raw = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        switch (field.Kind)
        {
            case "text" when value.ValueKind == JsonValueKind.String && raw.Length <= 512 &&
                !raw.Any(char.IsControl) && (field.Element.Name.LocalName != "Name" ||
                !string.IsNullOrWhiteSpace(raw) && raw.IndexOfAny(Path.GetInvalidFileNameChars()) < 0):
                return XmlConvert.VerifyXmlChars(raw);
            case "boolean" when bool.TryParse(raw, out bool flag): return XmlConvert.ToString(flag);
            case "integer" when int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i):
                if (field.Element.Name.LocalName == "Channel" && i < 1) throw Error("CHANNEL");
                return XmlConvert.ToString(i);
            case "number" when double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d):
                if (field.Element.Name.LocalName == "Scale" && d == 0 ||
                    field.Element.Name.LocalName == "Increment" && d <= 0) throw Error("AXIS_VALUE");
                return XmlConvert.ToString(d);
            case "axisControl" when raw is "Manual" or "Continues" or "Indexed": return raw;
            default: throw Error("VALUE");
        }
    }

    internal string Extract(string sourceSha256, string[] entries, CancellationToken token)
    {
        if (!digest.Equals(sourceSha256, StringComparison.OrdinalIgnoreCase)) throw Error("DIGEST_MISMATCH");
        if (entries is not { Length: > 0 and <= 256 } || entries.Any(string.IsNullOrWhiteSpace) ||
            entries.Select(Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length) throw Error("ASSETS");
        var index = files.ToDictionary(p => Key(p.Key), p => p.Value, StringComparer.OrdinalIgnoreCase);
        var folder = StepImageDirectory.CreateKinematicDraft();
        try
        {
            var assets = new List<object>();
            foreach (string entry in entries.Select(Key))
            {
                token.ThrowIfCancellationRequested();
                if (!Asset(entry) || !index.TryGetValue(entry, out var data)) throw Error("ASSET");
                string ext = Path.GetExtension(entry).ToLowerInvariant();
                string name = $"asset-{assets.Count + 1:D4}" + ext, hash = Hash(data);
                bool empty = false;
                if (ext == ".osd") empty = OsdExchange.Read(data, token, out _).metadataOnly;
                else _ = ChStream.Read(data, token);
                folder.Write(name, data, hash);
                string path = Path.Combine(folder.Path, name);
                assets.Add(new { entry, path, sha256 = hash, image = ext == ".osd"
                    ? new { path, sha256 = hash, allowEmptyAxis = empty } : null });
            }
            return JsonSerializer.Serialize(new { sourceSha256 = digest, assets }, Json);
        }
        catch { folder.Cleanup(); throw; }
    }

    internal async Task<string> SaveCopy(string sourceSha256, JsonElement? edits, JsonElement? replacements,
        CancellationToken token, bool regeneratePreview = false, byte[]? original = null,
        Dictionary<XElement, string>? native = null, int graphEdits = 0, GraphSync? sync = null)
    {
        if (!digest.Equals(sourceSha256, StringComparison.OrdinalIgnoreCase)) throw Error("DIGEST_MISMATCH");
        var changes = new Dictionary<string, string>();
        if (edits is { } list)
        {
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 4096) throw Error("EDITS");
            var byId = fields.ToDictionary(f => f.Id);
            foreach (var edit in list.EnumerateArray())
            {
                var obj = KinematicTree.Fields(edit, "mma.edit", "id", "expected", "value");
                string id = KinematicTree.ReadText(obj["id"], "id");
                if (!byId.TryGetValue(id, out var field) || field.Kind == "readOnly" || changes.ContainsKey(id) ||
                    obj["expected"].ValueKind != JsonValueKind.String || obj["expected"].GetString() != field.Element.Value ||
                    obj["value"].ValueKind == JsonValueKind.Undefined) throw Error("FIELD_CONFLICT");
                string next = Format(field, obj["value"]);
                field.Element.Value = next;
                changes.Add(id, next);
                if (field.Element.Parent == xml.Root && field.Element.Name.LocalName == (mechanism ? "Caption" : "Name"))
                {
                    if (files.TryGetValue(Params, out var meta))
                    {
                        var info = ReadJson(meta);
                        info["model"] = next;
                        if (!mechanism) info["name"] = next;
                        files[Params] = JsonSerializer.SerializeToUtf8Bytes(info);
                    }
                    var renamed = xml.Root!.Elements().SingleOrDefault(e => e.Name.LocalName == "IsNameChanged");
                    if (renamed != null) renamed.Value = "true";
                }
            }
        }
        if (native is { Count: > 0 })
        {
            foreach (var (leaf, value) in native) leaf.Value = value;
            ValidateNativeChanges(native.Keys);
        }
        bool xmlChanged = changes.Count > 0 || native is { Count: > 0 } || graphEdits > 0;
        if (xmlChanged)
        {
            RefreshFrames(fields.Where(f=>changes.ContainsKey(f.Id)).Select(f=>f.Element)
                .Concat(native?.Keys.AsEnumerable() ?? []));
            using var stream = new MemoryStream();
            using (var writer = XmlWriter.Create(stream, new() { Encoding = new UTF8Encoding(false),
                OmitXmlDeclaration = xml.Declaration == null, NewLineHandling = NewLineHandling.Entitize }))
                xml.WriteTo(writer);
            files[description] = stream.ToArray();
            if (sync != null) SaveGraphSources(sync);
        }
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (replacements is { } items)
        {
            if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 256) throw Error("ASSETS");
            foreach (var item in items.EnumerateArray())
            {
                var obj = KinematicTree.Fields(item, "mma.asset", "entry", "path", "sha256");
                string entry = Key(KinematicTree.ReadText(obj["entry"], "entry"));
                string? name = files.Keys.SingleOrDefault(k => Key(k).Equals(entry, StringComparison.OrdinalIgnoreCase));
                if (!Asset(entry) || name == null || !replaced.Add(entry)) throw Error("ASSET");
                var path = LocalSnapshot.LocalPath(KinematicTree.ReadText(obj["path"], "path"), "MMA_PATH");
                var bytes = await LocalSnapshot.Read(path, "MMA_ASSET", token, 128 * MiB);
                if (!Hash(bytes).Equals(KinematicTree.ReadText(obj["sha256"], "sha256"), StringComparison.OrdinalIgnoreCase))
                    throw Error("ASSET_DIGEST");
                if (entry.EndsWith(".osd", StringComparison.OrdinalIgnoreCase)) _ = OsdExchange.Read(bytes, token, out _);
                else _ = ChStream.Read(bytes, token);
                if (files.Values.Sum(x => (long)x.Length) - files[name].Length + bytes.Length > ArchiveLimit) throw Error("SIZE");
                files[name] = bytes;
            }
        }
        if (!xmlChanged && replaced.Count == 0 && !regeneratePreview && original == null) throw Error("NO_EDITS");
        foreach (string key in replaced.Where(s => s.EndsWith(".osd", StringComparison.OrdinalIgnoreCase)))
        {
            string hull = Path.ChangeExtension(key, ".ch");
            if (files.Keys.Any(k => Key(k).Equals(hull, StringComparison.OrdinalIgnoreCase)) && !replaced.Contains(hull))
                throw Error("UPDATE_PAIRED_CH");
        }
        int previewBoundsOnly=0;
        if (regeneratePreview) files[PreviewEntry] = ArchivePreview.Render(xml.Root!, files, token,out previewBoundsOnly);
        byte[] outputBytes;
        if (original != null)
            outputBytes = UpdateNativeZip(original, xmlChanged, replaced, regeneratePreview, token, graphEdits > 0, sync?.Omitted);
        else
        {
            using var result = new MemoryStream();
            using (var zip = new ZipArchive(result, ZipArchiveMode.Create, true))
            {
                foreach (var (name, data) in files)
                {
                    token.ThrowIfCancellationRequested();
                    using var output = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                    output.Write(data);
                }
            }
            if (result.Length > ArchiveLimit) throw Error("SIZE");
            outputBytes = result.ToArray();
        }
        var check = new AssemblyArchive(outputBytes, token, mechanism);
        if (sync != null)
            foreach (var ordinal in sync.Sources.Keys) _ = check.ReadSource(ordinal) ?? throw Error("GRAPH_SYNC_READBACK");
        if (files.Count != check.files.Count || files.Any(p => !check.files[p.Key].AsSpan().SequenceEqual(p.Value)) ||
            native is { Count: > 0 } && !XNode.DeepEquals(xml.Root, check.xml.Root) ||
            check.fields.Count(f => changes.TryGetValue(f.Id, out var v) && v == f.Element.Value) != changes.Count)
            throw Error("READBACK");
        var folder = StepImageDirectory.CreateKinematicDraft();
        try
        {
            string name = mechanism ? "mechanism.mmm" : "assembly.mma";
            folder.Write(name, outputBytes, check.digest);
            return JsonSerializer.Serialize(new { path = Path.Combine(folder.Path, name), sha256 = check.digest,
                sourceSha256 = digest, project = original == null ? Info() : NativeInfo(), edited = changes.Keys,
                changedNativeFields = native?.Count ?? 0, graphEdits, byteIdentical = digest == check.digest,
                synchronization = sync?.Report, snapshotMayBeStale = sync?.HasStaleSource ?? ((xmlChanged || replaced.Count > 0) && files.Keys.Any(k =>
                    Key(k).StartsWith("MCP/definition-", StringComparison.OrdinalIgnoreCase))),
                replaced, archiveVerified = true,
                editorVerified = false, previewRegenerated = regeneratePreview, previewBoundsOnly }, Json);
        }
        catch { folder.Cleanup(); throw; }
    }
}
