using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "save_kinematic_cell", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Сохраняет ячейку в отдельную папку: проверенный штатный XML, OSD и переносимый контракт MCP с разъёмами и связями.")]
    public static Task<string> SaveKinematicCell(
        [Description("Название ячейки.")] string name,
        [Description("Группа ячейки.")] string group,
        [Description(KinematicCell.ModuleContract)] JsonElement modules,
        [Description(KinematicCell.LinkContract)] JsonElement? links = null,
        CancellationToken cancellationToken = default) =>
        Run(cancellationToken, () => KinematicCell.Save(name, group, modules, links, cancellationToken));

    [McpServerTool(Name = "open_kinematic_cell", ReadOnly = true, Idempotent = true),
     Description("Читает переносимый контракт ячейки, проверяет XML и OSD. По запросу переподключает модули и выбирает сменную оснастку. Возвращает аргументы черновика и повторного сохранения.")]
    public static Task<string> OpenKinematicCell(
        [Description("Локальный путь к cell.mm.json внутри сохранённой папки.")] string path,
        [Description("SHA-256 файла cell.mm.json из save_kinematic_cell.")] string sourceSha256,
        [Description(KinematicCell.ReconnectionContract)] JsonElement? reconnect = null,
        [Description("Массив {selector:'namespace:локальный_ID',activeNode:'локальный_ID_ветви_или_пустого_варианта'}.")]
        JsonElement? equipmentSelections = null,
        [Description("Заменить весь список межмодульных связей после чтения. " + KinematicCell.LinkContract)]
        JsonElement? rebindLinks = null,
        CancellationToken cancellationToken = default) =>
        Run(cancellationToken, () => KinematicCell.Open(path, sourceSha256, reconnect, equipmentSelections, rebindLinks,
            cancellationToken));
}

internal static partial class KinematicCell
{
    private const string PackageSchema = "mm.kinematic-cell-package/1";
    private const string ContractFile = "cell.mm.json";
    private const string XmlFile = "cell.xml";
    private const int ContractLimit = 16 * 1024 * 1024;
    private const long AssetLimit = 512L * 1024 * 1024;

    internal static async Task<object> Save(string name, string group, JsonElement modules, JsonElement? links, CancellationToken token)
    {
        JsonElement definition = Assemble(name, group, modules, links).Definition;
        var cell = KinematicTree.Parse(definition);
        Guid guid = Guid.NewGuid();
        byte[] xml = BuildXml(definition, cell, guid);
        string xmlSha256 = OsdTools.Hash(xml);
        var transforms = KinematicDriveExport.ImageTransforms(cell, KinematicDriveExport.Expand(cell));
        var authored = JsonNode.Parse(modules.GetRawText())!.AsArray();
        var exported = new Dictionary<string, string>(StringComparer.Ordinal);
        var folder = StepImageDirectory.CreateKinematicDraft();
        StepImageDirectory? images = null;
        try
        {
            long totalBytes = 0;
            foreach (var (id, image) in Images(authored))
            {
                var source = KinematicTree.ParseImage(JsonSerializer.SerializeToElement(image), id + ".image");
                byte[] original = await OsdTools.Snapshot(source.Path, source.Sha256, token);
                totalBytes += original.Length;
                if (totalBytes > AssetLimit) throw Error("cell OSD total exceeds 512 MiB");
                if (original.Length < 105) throw Error("invalid OSD for " + id);
                bool empty = MachineTools.IsMetadataOnly(original, new OsdLines(), token);
                if (empty && !source.AllowEmptyAxis) throw Error("OSD without primitives for " + id);

                string file = id + ".osd";
                byte[] visual = original;
                string relative = "Images/" + file;
                if (!empty && transforms.TryGetValue(id, out var matrix))
                {
                    // This copy retains the coordinates editable by MCP. The XML references
                    // the other copy, expressed in the XML joint's basis.
                    visual = OsdRigid.Apply(original, matrix, token);
                    totalBytes += visual.Length;
                    if (totalBytes > AssetLimit) throw Error("cell OSD total exceeds 512 MiB");
                    folder.Write(file, original, source.Sha256);
                    relative = file;
                }
                images ??= folder.CreateImagesFolder();
                string hash = OsdTools.Hash(visual);
                images.Write(file, visual, hash);
                exported.Add(id, hash);
                image["path"] = relative;
            }

            var manifest = new
            {
                schema = PackageSchema, name, group, guid, xmlSha256, modules = authored,
                links = links ?? JsonSerializer.SerializeToElement(Array.Empty<object>()), images = exported
            };
            byte[] contract = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonSerializerOptions.Web);
            if (contract.Length > ContractLimit) throw Error("cell contract exceeds 16 MiB");
            string sourceSha256 = OsdTools.Hash(contract);
            token.ThrowIfCancellationRequested();
            folder.Write(XmlFile, xml, xmlSha256);
            folder.Write(ContractFile, contract, sourceSha256);
            return new
            {
                schema = PackageSchema, folder = folder.Path, path = Path.Combine(folder.Path, ContractFile), sourceSha256,
                xmlPath = Path.Combine(folder.Path, XmlFile), xmlSha256, imageCount = exported.Count
            };
        }
        catch
        {
            images?.Cleanup();
            folder.Cleanup();
            throw;
        }
    }

    internal static async Task<object> Open(string path, string digest, JsonElement? reconnect, JsonElement? equipmentSelections,
        JsonElement? rebindLinks, CancellationToken token)
    {
        string local = LocalSnapshot.LocalPath(path, "KINEMATIC_CELL_PATH");
        string folder = Path.GetDirectoryName(local)!;
        byte[] bytes = await OsdTools.Snapshot(local, digest, token, ".json", limit: ContractLimit);
        var manifest = KinematicTree.Fields(ReadContract(bytes), "cell", "schema", "name", "group", "guid",
            "xmlSha256", "modules", "links", "images");
        string Read(string key) => KinematicTree.ReadText(manifest[key], "cell." + key);
        if (Read("schema") != PackageSchema || !Guid.TryParseExact(Read("guid"), "D", out Guid guid) || guid == Guid.Empty)
            throw Error("unsupported package schema or invalid GUID");
        string name = Read("name"), group = Read("group"), xmlSha256 = Read("xmlSha256");
        var links = manifest["links"];
        if (links.ValueKind != JsonValueKind.Array) throw Error("cell.links must be an array");
        var portableModules = manifest["modules"];
        var saved = Assemble(name, group, portableModules, links);
        var authored = JsonNode.Parse(portableModules.GetRawText())!.AsArray();
        var tree = KinematicTree.Parse(saved.Definition);
        byte[] xml = await OsdTools.Snapshot(Path.Combine(folder, XmlFile), xmlSha256, token, ".xml", limit: ContractLimit);
        CheckXml(saved.Definition, tree, guid, xml);
        var exported = KinematicTree.Fields(manifest["images"], "cell.images",
            tree.Nodes.Where(node => node.Image != null).Select(node => node.Id).ToArray());
        var transforms = KinematicDriveExport.ImageTransforms(tree, KinematicDriveExport.Expand(tree));
        long totalBytes = 0;
        foreach (var (id, image) in Images(authored))
        {
            var source = KinematicTree.ParseImage(JsonSerializer.SerializeToElement(image), id + ".image");
            string file = id + ".osd", xmlRelative = "Images/" + file;
            if (source.Path != xmlRelative && source.Path != file)
                throw Error("unexpected relative OSD path for " + id);
            string imagePath = Path.Combine(folder, source.Path);
            byte[] original = await OsdTools.Snapshot(imagePath, source.Sha256, token);
            totalBytes += original.Length;
            if (totalBytes > AssetLimit) throw Error("cell OSD total exceeds 512 MiB");
            if (original.Length < 105) throw Error("invalid OSD for " + id);
            bool empty = MachineTools.IsMetadataOnly(original, new OsdLines(), token);
            if (empty && !source.AllowEmptyAxis) throw Error("OSD without primitives for " + id);
            string expectedHash = KinematicTree.ReadText(exported[id], "cell.images." + id);
            if (!empty && transforms.TryGetValue(id, out var matrix))
            {
                if (source.Path != file || OsdTools.Hash(OsdRigid.Apply(original, matrix, token)) != expectedHash)
                    throw Error("OSD basis mismatch for " + id);
                byte[] visual = await OsdTools.Snapshot(Path.Combine(folder, xmlRelative), expectedHash, token);
                totalBytes += visual.Length;
                if (totalBytes > AssetLimit) throw Error("cell OSD total exceeds 512 MiB");
            }
            else if (source.Path != xmlRelative || source.Sha256 != expectedHash)
                throw Error("OSD mismatch for " + id);
            image["path"] = imagePath;
        }

        bool modified = ChangeConnections(authored, reconnect, equipmentSelections) || rebindLinks.HasValue;
        links = rebindLinks ?? links;
        var result = Assemble(name, group, JsonSerializer.SerializeToElement(authored), links);
        if (modified) _ = BuildXml(result.Definition, KinematicTree.Parse(result.Definition), guid);
        return new
        {
            schema = PackageSchema, savedXmlVerified = true, modified, result.Modules,
            draftArguments = new { definition = result.Definition },
            saveArguments = new { name, group, modules = authored, links }
        };
    }

    private static byte[] BuildXml(JsonElement definition, KinematicTree tree, Guid guid)
    {
        var doc = KinematicXml.Build(tree, definition, "MM_" + guid.ToString("N"), guid);
        byte[] bytes = SchemeDigest.SerializeNew(doc);
        if (bytes.Length > ContractLimit) throw Error("cell XML exceeds 16 MiB");
        _ = KinematicEditor.Check(definition, guid, doc, bytes);
        return bytes;
    }

    private static void CheckXml(JsonElement definition, KinematicTree tree, Guid guid, byte[] bytes)
    {
        var doc = KinematicXml.Build(tree, definition, "MM_" + guid.ToString("N"), guid);
        try { _ = KinematicEditor.Check(definition, guid, doc, bytes); }
        catch (XmlException) { throw Error("invalid cell XML"); }
    }

    private static JsonElement ReadContract(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            return document.RootElement.Clone();
        }
        catch (JsonException) { throw Error("invalid cell contract JSON"); }
    }

    private static IEnumerable<(string Id, JsonObject Image)> Images(JsonArray modules)
    {
        foreach (var module in modules)
        {
            string prefix = module!["namespace"]!.GetValue<string>() + "_";
            foreach (var node in module["definition"]!["nodes"]!.AsArray())
                if (node!["image"] is JsonObject image)
                    yield return (prefix + node["id"]!.GetValue<string>(), image);
        }
    }
}
