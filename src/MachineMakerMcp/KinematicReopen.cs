using System.ComponentModel;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "reopen_kinematic_draft", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Открыть локальную схему вместе с привязанными OSD и CH. Проверить содержимое и собрать definition для редактирования через create_kinematic_draft. Ссылки только внутри каталога XML, без запуска редактора.")]
    public static Task<string> ReopenKinematicDraft(
        [Description("Абсолютный локальный путь XML.")] string path,
        [Description("SHA-256 XML из create_kinematic_draft либо inspect_kinematic_template.")] string sourceSha256,
        CancellationToken cancellationToken = default,
        [Description("При изменении геометрии подготовить пересборку CH вместо переноса старых оболочек.")] bool rebuildCh = false) =>
        Run(cancellationToken, async () =>
        {
            var bytes = await Snapshot(path, sourceSha256?.ToLowerInvariant(), cancellationToken, ".xml", limit: LinksXmlLimit);
            ParseLinks(bytes, cancellationToken, includeSchemaPaths: true);
            var digest = SchemeDigest.Inspect(bytes);
            if (digest.Status is "invalid" or "mismatch")
                throw new McpException("KINEMATIC_CONTENT_HASH: inspect the changed XML before preparing a new template");
            var document = LoadDraftXml(bytes);
            var assets = await ReadDraftAssets(document, path, cancellationToken, rebuildCh: rebuildCh);
            var machine = assets.Machine;
            var definition = new Dictionary<string, object>
            {
                ["name"] = (string?)machine.Element("Name")?.Attribute("DefaultValue")
                    ?? (string?)machine.Attribute("Caption") ?? "Machine",
                ["template"] = new { path, sha256 = Hash(bytes) },
                ["images"] = assets.Images
            };
            if (!rebuildCh && assets.Hulls.Count > 0) definition["hulls"] = assets.Hulls;
            // Resolve the original source again under its pin, including the same
            // template validation as a save. Do not write a second machine on open.
            var guid = Guid.NewGuid();
            var plan = await PrepareKinematics(JsonSerializer.SerializeToElement(definition, JsonSerializerOptions.Web),
                "MM_" + guid.ToString("N"), guid, rebuildCh, cancellationToken, editorReady: true);
            return new
            {
                schema = "mm.reopen/1", schemeContentHash = digest, plan.XmlType, plan.Nodes, plan.Axes,
                driveSourceEmbedded = DriveSourceComments(document).Any(),
                assets.Report, draftArguments = new { definition, generateCh = rebuildCh, editorReady = true },
                machineCoreVerified = false, editorVerified = false
            };
        });

    private sealed record DraftAssets(XElement Machine, Dictionary<string,object> Images,
        Dictionary<string,object> Hulls, int Empty, long Bytes)
    {
        internal object Report => new { images = Images.Count, emptyAxes = Empty, hulls = Hulls.Count, bytes = Bytes };
    }

    private static async Task<DraftAssets> ReadDraftAssets(XDocument document, string path,
        CancellationToken token, Dictionary<string,string>? expected = null, bool rebuildCh = false,
        Dictionary<string,byte[]>? captureOsd = null)
    {
        if (document.Root?.Name != "SCCollection" ||
            document.Root.Elements("SCType").Where(e => e.Element("Schema") != null).ToArray() is not [var machine] ||
            machine.Elements("Schema").ToArray() is not [var schema])
            throw new McpException("KINEMATIC_TEMPLATE_LAYOUT");
        var images = new Dictionary<string,object>(StringComparer.Ordinal);
        var hulls = new Dictionary<string,object>(StringComparer.Ordinal);
        int empty = 0;
        long total = 0;
        var folder = Path.GetDirectoryName(path)!;
        async Task<(string Path, string Hash, byte[] Data)> Open(string reference, string extension)
        {
            var relative = RelativeModel(reference, extension) ?? throw new McpException("KINEMATIC_EDITOR_IMAGE_LINK");
            string? pin = null;
            if (expected != null && !expected.TryGetValue(relative, out pin))
                throw new McpException("KINEMATIC_EDITOR_IMAGE_LINK");
            string file = Path.Combine(folder, relative);
            var data = await Snapshot(file, pin, token, extension, optional: expected == null,
                limit: extension == ".ch" ? ChWorker.ChLimit : FileLimit);
            total += data.Length;
            if (expected == null && total > 512L * 1024 * 1024) throw new McpException("KINEMATIC_PACKAGE_LIMIT");
            return (file, pin ?? Hash(data), data);
        }
        foreach (var link in document.Descendants("ImageFile"))
        {
            token.ThrowIfCancellationRequested();
            string? reference = (string?)link.Attribute("DefaultValue");
            string? ch = (string?)link.Attribute("CHFileName");
            if (reference == "" && ch == null) continue;
            if (string.IsNullOrEmpty(reference) || !link.Ancestors().Contains(schema) ||
                link.HasElements || !string.IsNullOrWhiteSpace(link.Value))
                throw new McpException("KINEMATIC_EDITOR_IMAGE_LINK");
            string key = KinematicCollisions.Id(link.Parent!);
            var osd = await Open(reference, ".osd");
            if (captureOsd != null && !captureOsd.TryAdd(reference.Replace('\\','/'), osd.Data))
                throw new McpException("KINEMATIC_DRIVE_SOURCE_IMAGE: " + key);
            var info = OsdExchange.Read(osd.Data, token, out _);
            if (info.metadataOnly) empty++;
            if (!images.TryAdd(key, new { path = osd.Path, sha256 = osd.Hash, allowEmptyAxis = info.metadataOnly }))
                throw new McpException("KINEMATIC_TEMPLATE_BINDING: " + key);
            // MM19 may keep the project filename for CH while renaming the OSD.
            // Rebuilding only needs the OSD and must never open the old hull.
            if (rebuildCh)
            {
                if (!string.IsNullOrEmpty(ch) && RelativeModel(ch, ".ch") == null)
                    throw new McpException("KINEMATIC_EDITOR_IMAGE_LINK");
                continue;
            }
            if (string.IsNullOrEmpty(ch)) continue;
            if (info.metadataOnly || !string.Equals(Path.ChangeExtension(reference.Replace('\\','/'), ".ch"),
                    ch.Replace('\\','/'), StringComparison.OrdinalIgnoreCase))
                throw new McpException("KINEMATIC_TEMPLATE_HULL_MISMATCH: " + key);
            var hull = await Open(ch, ".ch");
            SwissHulls.Verify(hull.Data, SwissHulls.ValidateOsd(osd.Data, token), token, preset: null, editorRoundoff: true);
            hulls.Add(key, new { path = hull.Path, sha256 = hull.Hash });
        }
        if (expected != null && images.Count + hulls.Count != expected.Count)
            throw new McpException("KINEMATIC_EDITOR_IMAGE_LINK");
        return new(machine, images, hulls, empty, total);
    }
}
