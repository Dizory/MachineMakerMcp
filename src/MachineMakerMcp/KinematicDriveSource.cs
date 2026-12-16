using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    // Keep authoring data outside SCCollection. The executable model consists
    // solely of declared machine nodes. A reader may discard XML comments.
    private const string DriveSourcePrefix = "MachineMakerMcp.Drives.v1 ";
    private static IEnumerable<XComment> DriveSourceComments(XDocument document) =>
        document.Nodes().OfType<XComment>().Where(n => n.Value.StartsWith(DriveSourcePrefix, StringComparison.Ordinal));

    private static byte[] DriveProjection(XDocument document)
    {
        var root = new XElement(document.Root!);
        root.Elements("SCType").Where(n => (string?)n.Attribute("ID") == SchemeDigest.Id).Remove();
        var machine = root.Elements("SCType").Single(n => n.Element("Schema") != null);
        machine.Elements("SCType").Where(n => (string?)n.Attribute("ID") == EditorBuild.Node).Remove();
        // CH is verified against the OSD by ReadDraftAssets. Rebuilding the
        // physical projection alone does not generate collision files.
        root.Descendants("ImageFile").Attributes("CHFileName").Remove();
        root.DescendantNodes().OfType<XText>().Where(t => t.Parent!.HasElements && string.IsNullOrWhiteSpace(t.Value)).Remove();
        return Encoding.UTF8.GetBytes(root.ToString(SaveOptions.DisableFormatting));
    }

    private static void StoreDriveSource(XDocument document, ArchiveSource source, JsonElement? drives,
        Dictionary<string, string> assets, bool generateCh, int chPreset, int chMaxHulls)
    {
        var models = assets.Where(p => p.Key.EndsWith(".osd", StringComparison.OrdinalIgnoreCase))
            .Select(p => new { name = p.Key.Replace('\\','/'), sha256 = p.Value })
            .OrderBy(x => x.name, StringComparer.Ordinal);
        var data = source.Encode(Hash(DriveProjection(document)), Hash(JsonSerializer.SerializeToUtf8Bytes(models)));
        var record = JsonNode.Parse(data)!.AsObject();
        if (drives.HasValue) record["coupledDrives"] = JsonSerializer.SerializeToNode(drives.Value);
        record["generateCh"] = generateCh;
        record["chPreset"] = chPreset;
        record["chMaxHulls"] = chMaxHulls;
        document.Root!.AddAfterSelf(new XComment(DriveSourcePrefix +
            Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(record))));
    }

    [McpServerTool(Name = "restore_kinematic_drives", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Восстановить исходные формулы приводов и OSD из XML, созданного create_kinematic_draft с preserveDriveSource. " +
        "Проверяет соответствие XML, исходной кинематики и геометрии, выдаёт draftArguments для повторной правки. " +
        "Требуется исходный комментарий MCP. Для обычного XML используйте reopen_kinematic_draft.")]
    public static Task<string> RestoreKinematicDrives(
        [Description("Локальная схема рядом с её папкой Images.")] string path,
        [Description("SHA-256 XML.")] string sourceSha256, CancellationToken cancellationToken = default) =>
        Run(cancellationToken, async () =>
        {
            var bytes = await Snapshot(path, sourceSha256?.ToLowerInvariant(), cancellationToken, ".xml", limit: LinksXmlLimit);
            ParseLinks(bytes, cancellationToken, includeSchemaPaths: true);
            var document = LoadDraftXml(bytes);
            if (DriveSourceComments(document).Take(2).ToArray() is not [var comment])
                throw new McpException("KINEMATIC_DRIVE_SOURCE_MISSING: expected one drive source comment");
            var digest = SchemeDigest.Inspect(bytes);
            if (digest.Status is "invalid" or "mismatch") throw new McpException("KINEMATIC_CONTENT_HASH");
            var folder = StepImageDirectory.CreateKinematicDraft();
            try
            {
                return await Recover(folder);
            }
            catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or
                NullReferenceException or ArgumentException or KeyNotFoundException or OverflowException)
            {
                folder.Cleanup();
                throw new McpException("KINEMATIC_DRIVE_SOURCE_INVALID");
            }
            catch { folder.Cleanup(); throw; }

            async Task<object> Recover(StepImageDirectory output)
            {
                var data = Convert.FromBase64String(comment.Value[DriveSourcePrefix.Length..]);
                var record = JsonNode.Parse(data, documentOptions: new() { AllowDuplicateProperties = false })!.AsObject();
                if (record["definition"]?["nodes"] is not JsonArray || record["definition"]?["template"] != null ||
                    record["definition"]?["swiss"] != null || record["definition"]?["images"] != null)
                    throw new McpException("KINEMATIC_DRIVE_SOURCE_INVALID");
                var models = new Dictionary<string,byte[]>(StringComparer.Ordinal);
                var assets = await ReadDraftAssets(document, path, cancellationToken, captureOsd: models);
                var projection = DriveProjection(document);
                var source = ArchiveSource.Decode(data, projection, models, 0);
                var definition = source.Extract(models.Values, output, cancellationToken);
                var drives = record["coupledDrives"]?.Deserialize<JsonElement>();
                bool generateCh = record["generateCh"]!.GetValue<bool>();
                int chPreset = record["chPreset"]!.GetValue<int>(), chMaxHulls = record["chMaxHulls"]!.GetValue<int>();
                if (chPreset is not (1 or 2) || chMaxHulls is < 1 or > 64 ||
                    !generateCh && (assets.Hulls.Count != 0 || chPreset != 1 || chMaxHulls != 1))
                    throw new McpException("KINEMATIC_DRIVE_SOURCE_CH");
                var machine = assets.Machine;
                if (!Guid.TryParse((string?)machine.Element("GUID")?.Attribute("DefaultValue"), out var guid))
                    throw new McpException("KINEMATIC_DRIVE_SOURCE_GUID");
                JsonElement resolved = drives is { } laws
                    ? KinematicCoupledDrive.Expand(definition, laws, cancellationToken).Definition : definition;
                var plan = await PrepareKinematics(resolved, "MM_" + guid.ToString("N"), guid, generateCh, cancellationToken);
                if (!DriveProjection(plan.Doc).AsSpan().SequenceEqual(projection))
                    throw new McpException("KINEMATIC_DRIVE_SOURCE_PROJECTION");
                bool editorReady = machine.Elements("SCType").Any(n => (string?)n.Attribute("ID") == EditorBuild.Node);
                return new
                {
                    schema = "mm.drive-source/1", sourceSha256 = Hash(bytes), schemeContentHash = digest,
                    plan.RequiresExternalCoordination, plan.NonlinearDrives, assets = assets.Report,
                    draftArguments = new { definition, coupledDrives = drives, generateCh, chPreset, chMaxHulls, editorReady,
                        preserveDriveSource = true },
                    previewArguments = new { definition, coupledDrives = drives },
                    compiledPreviewArguments = new { definition = resolved }
                };
            }
        });
}
