using System.ComponentModel;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "open_native_archive", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Открыть сторонний .mma или .mmm v1/v2 для правки без преобразования в упрощённое дерево. Выдаёт переносимую копию, полный XML, индекс узлов и ссылки на оси для save_native_archive. Никакие файлы проекта не исполняются.")]
    public static async Task<string> OpenNativeArchive(string path, CancellationToken cancellationToken,
        string? sourceSha256 = null)
    {
        var (data, original) = await AssemblyArchive.NativeLoad(path, sourceSha256, cancellationToken);
        return data.OpenNative(original, cancellationToken);
    }

    [McpServerTool(Name = "save_native_archive", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Сохранить новую копию стороннего архива. axisEdits=[{key:'a1',max:100,control:'Manual'}] по open_native_archive. Допустимы min,max,home,design,increment,hasBrake,control. Для отдельных значений других свойств передайте editedXmlPath и editedXmlSha256. Структура, идентификаторы и ссылки сохраняются. Без правок возвращается точная копия.")]
    public static async Task<string> SaveNativeArchive(string path, string sourceSha256, CancellationToken cancellationToken,
        JsonElement? axisEdits = null, string? editedXmlPath = null, string? editedXmlSha256 = null,
        JsonElement? replacements = null, bool regeneratePreview = false,
        [Description("Допустимые строковые значения неизвестных полей расширения по имени XML, например {VendorMode:['basic','expert']}. Укажите исходное и новое значение. Штатные ссылки и перечисления защищены.")] JsonElement? extensionValues = null)
    {
        if (string.IsNullOrWhiteSpace(sourceSha256)) throw new McpException("MMA_DIGEST_MISMATCH");
        var (data, original) = await AssemblyArchive.NativeLoad(path, sourceSha256, cancellationToken);
        return await data.SaveNative(original, axisEdits, editedXmlPath, editedXmlSha256, replacements,
            regeneratePreview, cancellationToken, extensionValues);
    }
}

internal sealed partial class AssemblyArchive
{
    // Do not instantiate a vendor type or flatten its graph. Reference identity is local to this file.
    internal static async Task<(AssemblyArchive Archive, byte[] Bytes)> NativeLoad(string path, string? sha, CancellationToken token)
    {
        string extension = Path.GetExtension(path)?.ToLowerInvariant() ?? "";
        if (extension is not (".mma" or ".mmm")) throw Error("PATH");
        byte[] raw = await LocalSnapshot.Read(LocalSnapshot.LocalPath(path, "MMA_PATH"), "MMA", token, ArchiveLimit);
        try
        {
            var archive = new AssemblyArchive(raw, token, extension == ".mmm");
            if (sha != null && !archive.digest.Equals(sha, StringComparison.OrdinalIgnoreCase)) throw Error("DIGEST_MISMATCH");
            return (archive, raw);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or XmlException or JsonException or InvalidOperationException)
        { throw Error("INVALID_ARCHIVE"); }
    }

    private static string? NativeLabel(XElement? element)
    {
        if (element == null || element.HasElements) return null;
        var text = element.Value;
        return text.Length <= 512 ? text : text[..512] + "…";
    }

    private object NativeInfo() => new
    {
        serializerVersion = version, handedness = version == 1 ? "left" : "right",
        type = TypeName(xml.Root!), name = NativeLabel(Child(xml.Root, mechanism ? "Caption" : "Name")),
        mechanisms = mechanism ? 1 : Child(xml.Root, "Mechanisms")!.Elements().Count(),
        entries = files.Count, description
    };

    private sealed record NativeAxis(string Key, XElement Parameters, XElement[] Joints, XElement[] Parts);

    private NativeAxis[] NativeAxes(Dictionary<string, XElement> ids)
    {
        var axes = new Dictionary<XElement, HashSet<XElement>>();
        var joints = new Dictionary<XElement, HashSet<XElement>>();
        foreach (var link in xml.Descendants().Where(n => n.Name.LocalName == "AxisParameters"))
        {
            var axis = Resolve(link, ids);
            if (Child(axis, "Address") == null || link.Parent == null) continue;
            if (!axes.TryGetValue(axis, out var parts)) axes.Add(axis, parts = []);
            parts.Add(link.Parent);
        }
        // A DCS object may be first serialized below a socket, then referenced from Nodes.
        // Match the endpoints, never the order or adjacency of elements on disk.
        foreach (var candidate in xml.Descendants().Where(e => e.HasElements &&
            (Child(e, "DesignTimeValue") != null || Child(e, "Min") != null && Child(e, "Max") != null)))
        {
            if (Child(candidate, "Child") is not { } target ||
                Child(Resolve(target, ids), "Owner") is not { } owner) continue;
            var part = Resolve(owner, ids);
            if (Child(part, "AxisParameters") is not { } link) continue;
            var axis = Resolve(link, ids);
            if (!axes.ContainsKey(axis)) continue;
            if (!joints.TryGetValue(axis, out var set)) joints.Add(axis, set = []);
            set.Add(candidate);
        }
        return axes.Select((p, i) => new NativeAxis("a" + (i + 1).ToString(CultureInfo.InvariantCulture),
            p.Key, joints.GetValueOrDefault(p.Key)?.ToArray() ?? [], p.Value.ToArray())).ToArray();
    }

    private static object NativeAxisInfo(NativeAxis axis, bool preview = false) => new
    {
        axis.Key, address = NativeLabel(Child(axis.Parameters, "Address")), channel = NativeLabel(Child(axis.Parameters, "Channel")),
        control = NativeLabel(Child(axis.Parameters, "Control")), scale = NativeLabel(Child(axis.Parameters, "Scale")),
        increment = NativeLabel(Child(axis.Parameters, "Increment")), hasBrake = NativeLabel(Child(axis.Parameters, "HasBrake")),
        partCount = axis.Parts.Length, jointCount = axis.Joints.Length,
        parts = axis.Parts.Take(preview ? 8 : int.MaxValue).Select(p => new { name = NativeLabel(Child(p, "Name")), guid = NativeLabel(Child(p, "GUID")) }),
        joints = axis.Joints.Take(preview ? 8 : int.MaxValue).Select(j => new
        {
            type = TypeName(j), min = NativeLabel(Child(j, "Min")), max = NativeLabel(Child(j, "Max")),
            home = NativeLabel(Child(j, "Home")), design = NativeLabel(Child(j, "DesignTimeValue"))
        })
    };

    internal string OpenNative(byte[] original, CancellationToken token)
    {
        var ids = Objects(xml.Root!);
        if (ids.Keys.Any(id => id.Length > 256)) throw Error("NATIVE_REFERENCE_SIZE");
        var axes = NativeAxes(ids);
        var folder = StepImageDirectory.CreateKinematicDraft();
        try
        {
            string Write(string name, byte[] data)
            {
                token.ThrowIfCancellationRequested();
                folder.Write(name, data, Hash(data));
                return Path.Combine(folder.Path, name);
            }
            string archive = Write(mechanism ? "source.mmm" : "source.mma", original);
            string descriptionPath = Write(description, files[description]);
            // The XML remains authoritative, including anonymous objects and unknown properties.
            var index = new
            {
                schema = "mm.native-graph/1", project = NativeInfo(), sourceSha256 = digest,
                axes = axes.Select(a => NativeAxisInfo(a)),
                objects = ids.Select(p => new
                {
                    id = p.Key, type = TypeName(p.Value), tag = p.Value.Name.LocalName,
                    name = NativeLabel(Child(p.Value, "Name")) ?? NativeLabel(Child(p.Value, "Caption")),
                    guid = NativeLabel(Child(p.Value, "GUID")) ?? NativeLabel(Child(p.Value, "Guid")),
                    parent = p.Value.Ancestors().Select(a => (string?)a.Attribute(References + "Id")).FirstOrDefault(v => v != null)
                }),
                links = xml.Descendants().Where(e => e.Attribute(References + "Ref") != null).Select(e => new
                {
                    source = e.Ancestors().Select(a => (string?)a.Attribute(References + "Id")).FirstOrDefault(v => v != null),
                    field = e.Name.LocalName, target = e.Attribute(References + "Ref")!.Value
                }),
                entries = files.Select(p => new { entry = p.Key, bytes = p.Value.Length, sha256 = Hash(p.Value) })
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(index, Json);
            string indexPath = Write("graph.json", bytes);
            return JsonSerializer.Serialize(new
            {
                project = NativeInfo(), sourceSha256 = digest, indexPath, descriptionPath,
                descriptionSha256 = Hash(files[description]), objectCount = ids.Count,
                axisCount = axes.Length, axes = axes.Take(64).Select(a => NativeAxisInfo(a, true)),
                saveArguments = new { path = archive, sourceSha256 = digest }
            }, Json);
        }
        catch { folder.Cleanup(); throw; }
    }

    internal async Task<string> SaveNative(byte[] original, JsonElement? axisEdits, string? xmlPath, string? xmlSha,
        JsonElement? replacements, bool regeneratePreview, CancellationToken token, JsonElement? extensionValues)
    {
        var changes = new Dictionary<XElement, string>();
        var choices = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (extensionValues is { } allowed)
        {
            if (xmlPath == null || allowed.ValueKind != JsonValueKind.Object) throw Error("NATIVE_EXTENSION_VALUES");
            foreach (var member in allowed.EnumerateObject())
            {
                if (choices.Count >= 128 || member.Value.ValueKind != JsonValueKind.Array ||
                    member.Value.GetArrayLength() is < 2 or > 256 ||
                    member.Value.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String || v.GetString()!.Length > 2048) ||
                    !choices.TryAdd(member.Name, member.Value.EnumerateArray().Select(v => v.GetString()!).ToHashSet(StringComparer.Ordinal)))
                    throw Error("NATIVE_EXTENSION_VALUES");
            }
        }
        if (xmlPath != null || xmlSha != null)
        {
            if (string.IsNullOrWhiteSpace(xmlPath) || string.IsNullOrWhiteSpace(xmlSha) ||
                !string.Equals(Path.GetExtension(xmlPath), ".xml", StringComparison.OrdinalIgnoreCase))
                throw Error("NATIVE_XML_PATH");
            var data = await LocalSnapshot.Read(LocalSnapshot.LocalPath(xmlPath, "MMA_PATH"), "MMA_XML", token, 128 * MiB);
            if (!Hash(data).Equals(xmlSha, StringComparison.OrdinalIgnoreCase)) throw Error("NATIVE_XML_DIGEST");
            XDocument edited;
            try { edited = ParseDescription(data); }
            catch (XmlException) { throw Error("NATIVE_XML_INVALID"); }
            Compare(xml.Root!, edited.Root!);
        }
        if (axisEdits is { } edits)
        {
            if (edits.ValueKind != JsonValueKind.Array || edits.GetArrayLength() > 512) throw Error("NATIVE_EDITS");
            var axes = NativeAxes(Objects(xml.Root!)).ToDictionary(a => a.Key);
            var seen = new HashSet<string>();
            foreach (var item in edits.EnumerateArray())
            {
                var values = KinematicTree.Fields(item, "axisEdits", "key", "min", "max", "home", "design",
                    "control", "increment", "hasBrake");
                string key = KinematicTree.ReadText(values["key"], "key");
                if (!axes.TryGetValue(key, out var axis) || !seen.Add(key)) throw Error("NATIVE_AXIS_KEY");
                foreach (var (member, value) in values.Where(p => p.Key != "key" && p.Value.ValueKind != JsonValueKind.Undefined))
                {
                    bool motion = member is "min" or "max" or "home" or "design";
                    var owner = !motion ? axis.Parameters :
                        axis.Joints is [var joint] ? joint : throw Error("NATIVE_JOINT_AMBIGUOUS: " + key);
                    string name = member == "design" ? "DesignTimeValue" : char.ToUpperInvariant(member[0]) + member[1..];
                    if (owner.Elements().Where(e => e.Name.LocalName == name).Take(2).ToArray() is not [var field] ||
                        field.HasElements || field.Attribute(References + "Ref") != null || ChannelNil(field))
                        throw Error("NATIVE_MISSING_FIELD: " + key + "." + name);
                    string kind = member switch { "control" => "axisControl", "hasBrake" => "boolean", _ => "number" };
                    var supplied = member == "control" && value.ValueKind == JsonValueKind.String && value.GetString() == "CNC"
                        ? JsonSerializer.SerializeToElement("Continues") : value;
                    Set(field, Format(new("", name, null, kind, field), supplied));
                }
            }
        }
        return await SaveCopy(digest, null, replacements, token, regeneratePreview, original, changes);

        void Set(XElement member, string next)
        {
            if (changes.Count >= 65536) throw Error("NATIVE_EDIT_LIMIT");
            if (next != member.Value && !changes.TryAdd(member, next)) throw Error("NATIVE_DUPLICATE_EDIT");
        }

        // Accept scalar changes only. Preserve the source's exact object relationships, namespaces,
        // extension attributes, comments and ordering. Never deserialize the caller's document as objects.
        void Compare(XElement left, XElement right)
        {
            token.ThrowIfCancellationRequested();
            if (left.Name != right.Name || left.Attributes().Count() != right.Attributes().Count() ||
                left.Attributes().Any(a => (string?)right.Attribute(a.Name) != a.Value) ||
                left.HasElements != right.HasElements) throw Error("NATIVE_STRUCTURE: " + left.Name.LocalName);
            if (left.HasElements)
            {
                using var children = right.Elements().GetEnumerator();
                foreach (var child in left.Elements())
                {
                    if (!children.MoveNext()) throw Error("NATIVE_STRUCTURE");
                    Compare(child, children.Current);
                }
                if (children.MoveNext()) throw Error("NATIVE_STRUCTURE");
                return;
            }
            if (left.Value == right.Value) return;
            string name = left.Name.LocalName;
            if (IsGraphRecipe(left) || IsGraphRecipe(right) || ChannelNil(left) || left.Attribute(References + "Ref") != null ||
                left.Nodes().Any(n => n is not XText) || right.Nodes().Any(n => n is not XText) ||
                left.Parent?.Name.LocalName == "Matrix" || left == Child(xml.Root, mechanism ? "Caption" : "Name") ||
                name.Equals("Key", StringComparison.OrdinalIgnoreCase) || name.Equals("Address", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("Id", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Version", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Path", StringComparison.OrdinalIgnoreCase) || name.Contains("File", StringComparison.OrdinalIgnoreCase) ||
                name is "IsNameChanged" or "LinkedAxisName" or "Mode" or "RobotType" or "RobotTemplateName" ||
                left.Ancestors().Any(e => e.Name.LocalName == "Parameters") || Guid.TryParse(left.Value, out _))
                throw Error("NATIVE_PROTECTED: " + name);
            if (ArchiveGraph.NativeChoices(left) is { } variants)
            {
                if (!variants.Contains(right.Value, StringComparer.Ordinal)) throw Error("NATIVE_ENUM: " + name);
                Set(left, right.Value);
                return;
            }
            string kind = Kind(left);
            if (kind == "readOnly")
            {
                if (!choices.TryGetValue(name, out var variantsForMember) ||
                    !variantsForMember.Contains(left.Value) || !variantsForMember.Contains(right.Value))
                    throw Error("NATIVE_VALUE: " + name);
                Set(left, right.Value);
            }
            else Set(left, Format(new("", name, null, kind, left), JsonSerializer.SerializeToElement(right.Value)));
        }
    }

    private static void ValidateNativeChanges(IEnumerable<XElement> changed)
    {
        foreach (var joint in changed.Where(e => e.Name.LocalName is "Min" or "Max" or "Home" or "DesignTimeValue")
            .Select(e => e.Parent!).Distinct())
        {
            if (Child(joint, "Min") == null || Child(joint, "Max") == null ||
                Child(joint, "IsLimitsEnabled")?.Value is "false" or "0") continue;
            double Number(string key) =>
                double.TryParse(Child(joint, key)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n)
                && float.IsFinite((float)n) ? n : throw Error("NATIVE_AXIS_VALUE");
            double min = Number("Min"), max = Number("Max");
            if (min > max || Child(joint, "Home") != null && (Number("Home") < min || Number("Home") > max))
                throw Error("NATIVE_AXIS_LIMITS");
        }
    }

    private byte[] UpdateNativeZip(byte[] original, bool xmlChanged, HashSet<string> replaced, bool preview,
        CancellationToken token, bool structural = false, string[]? omitted = null)
    {
        if (!xmlChanged && replaced.Count == 0 && !preview) return original;
        using var buffer = new MemoryStream();
        buffer.Write(original);
        buffer.Position = 0;
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, true))
        {
            foreach (var name in omitted ?? []) zip.GetEntry(name)?.Delete();
            foreach (var (name, data) in files)
            {
                token.ThrowIfCancellationRequested();
                if (!(structural && (name.Equals(Params, StringComparison.OrdinalIgnoreCase) || zip.GetEntry(name) == null ||
                    name.StartsWith("MCP/definition-", StringComparison.Ordinal) || name.StartsWith("MCP/scheme-", StringComparison.Ordinal)) ||
                    xmlChanged && name.Equals(description, StringComparison.OrdinalIgnoreCase) ||
                    preview && name.Equals(PreviewEntry, StringComparison.OrdinalIgnoreCase) || replaced.Contains(Key(name)))) continue;
                var entry = zip.GetEntry(name) ?? zip.CreateEntry(name, CompressionLevel.Fastest);
                using var target = entry.Open();
                target.SetLength(0);
                target.Write(data);
            }
        }
        if (buffer.Length > ArchiveLimit) throw Error("SIZE");
        return buffer.ToArray();
    }
}
