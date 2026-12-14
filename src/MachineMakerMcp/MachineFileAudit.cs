using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private sealed record MachineLink(LinkOccurrence Source, LinkTarget Osd, LinkTarget Ch)
    {
        // Unassigned links and empty axes are permitted outside the caller's required set.
        internal bool ReferencesValid => Ch.Status == "ok" ? Osd.Status == "ok" :
            Ch.Status == "unassigned" && Osd.Status is "ok" or "unassigned" or "metadata_only" or "no_surface";
    }

    [McpServerTool(Name = "audit_machine_files", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Проверить файлы модели по локальному XML. Читает все ImageFile и их CHFileName. " +
        "Для каждого обязательного узла нужны одна ссылка, поверхность OSD и оболочки CH v1. " +
        "Смотрите complete, requiredBodies и links. Без проверки соответствия формы, кинематики и столкновений.")]
    public static Task<string> AuditMachineFiles(
        [Description("Полный локальный путь к XML станка.")] string path,
        [Description("SHA-256 XML, 64 строчные шестнадцатеричные цифры.")] string sourceSha256,
        [Description("От 1 до 512 разных ID прямых родителей ImageFile. При отсутствии ID укажите имя элемента, например AxisX1 и AxisB.")]
        string[] requiredBodies, CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        if (requiredBodies is not { Length: > 0 and <= LinksCountLimit } ||
            requiredBodies.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 255 || id.Trim() != id) ||
            requiredBodies.Distinct(StringComparer.Ordinal).Count() != requiredBodies.Length)
            throw new McpException("MACHINE_REQUIRED_BODIES");

        byte[] xml = await Snapshot(path, sourceSha256, cancellationToken, ".xml", limit: LinksXmlLimit);
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var occurrences = ParseLinks(xml, cancellationToken);
        var reader = new LinkReader(folder, cancellationToken, audit: true);
        var links = new List<MachineLink>(occurrences.Count);
        foreach (var occurrence in occurrences)
        {
            if (occurrence.ParentId is { Length: > 255 }) throw new McpException("MACHINE_PARENT_ID_LIMIT");
            var (_, osd) = await reader.Resolve(occurrence.Reference, ".osd");
            var (_, ch) = await reader.Resolve(occurrence.ChReference, ".ch");
            links.Add(new(occurrence, osd, ch));
        }

        var byParent = links.ToLookup(link => link.Source.ParentId, StringComparer.Ordinal);
        var bodies = requiredBodies.Select(id =>
        {
            var matches = byParent[id];
            int count = matches.Count();
            string status = count switch
            {
                0 => "missing_link",
                > 1 => "ambiguous_link",
                _ when matches.First().Osd.Status != "ok" => "osd_required",
                _ when matches.First().Ch.Status != "ok" => "ch_required",
                _ => "ok"
            };
            return new { id, status, linkCount = count };
        }).ToArray();

        return new
        {
            schema = "mm.machine-files/1", sourceSha256, reader.UniqueBytes, linkCount = links.Count,
            complete = bodies.All(body => body.status == "ok") && links.All(link => link.ReferencesValid),
            requiredBodies = bodies,
            links = links.Select(link => new
            {
                link.Source.ParentId, link.ReferencesValid,
                osd = new
                {
                    link.Source.Reference, link.Osd.Status, link.Osd.Sha256, link.Osd.ByteCount, link.Osd.SurfaceTriangles
                },
                ch = new
                {
                    reference = link.Source.ChReference, link.Ch.Status, link.Ch.Sha256, link.Ch.ByteCount,
                    link.Ch.HullData
                }
            }).ToArray(),
            branchActivityChecked = false, shapeMatchChecked = false, motionChecked = false, collisionsChecked = false
        };
    });
}
