using System.ComponentModel;
using System.Text;
using System.Xml;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private const int LinksXmlLimit = 4 * 1024 * 1024;
    private const int LinksByteLimit = 64 * 1024 * 1024;
    private const int LinksDepthLimit = 64;
    private const int LinksCountLimit = 512;

    private sealed record LinkOccurrence(string[] NodePath, string? Reference);
    private sealed record LinkTarget(string Status, string? Sha256 = null, string? PayloadSha256 = null,
        int? ByteCount = null, bool? MetadataOnly = null);
    private sealed record LinkResult(LinkOccurrence Occurrence, string? RelativePath, LinkTarget Target);
    private sealed record PendingLink(int Depth, int Index, StringBuilder Text);

    [McpServerTool(Name = "inspect_osd_links", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Статически прочитать ImageFile из локального XML. Для относительных ссылок на OSD " +
        "проверить наличие, SHA-256, повторные назначения и одинаковые потоки. Не определяет активность ветвей или позы.")]
    public static Task<string> InspectLinks(string path, string sourceSha256,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        byte[] xml = await Snapshot(path, sourceSha256, cancellationToken, ".xml", limit: LinksXmlLimit);
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var occurrences = ParseLinks(xml, cancellationToken);
        var targets = new Dictionary<string, LinkTarget>(StringComparer.OrdinalIgnoreCase);
        var results = new List<LinkResult>(occurrences.Count);
        int uniqueBytes = 0;
        foreach (var occurrence in occurrences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? reference = occurrence.Reference;
            if (string.IsNullOrWhiteSpace(reference))
            {
                results.Add(new LinkResult(occurrence, null, new LinkTarget("unassigned")));
                continue;
            }

            string? relative = RelativeOsd(reference);
            if (relative == null)
            {
                results.Add(new LinkResult(occurrence, null, new LinkTarget("invalid_path")));
                continue;
            }

            if (!targets.TryGetValue(relative, out LinkTarget? target))
            {
                target = await ReadLinkTarget(folder, relative, LinksByteLimit - uniqueBytes, cancellationToken);
                uniqueBytes += target.ByteCount ?? 0;
                targets.Add(relative, target);
            }
            results.Add(new LinkResult(occurrence, relative, target));
        }

        var paths = results.Where(link => link.RelativePath != null)
            .GroupBy(link => link.RelativePath!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var payloads = results.Where(link => link.Target.PayloadSha256 != null)
            .GroupBy(link => link.Target.PayloadSha256!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        return new
        {
            schema = "mm.osd-links/1", sourceSha256 = Hash(xml), linkCount = results.Count, uniqueBytes,
            branchActivityChecked = false, posesChecked = false,
            links = results.Select(link => new
            {
                link.Occurrence.NodePath, link.Occurrence.Reference, link.RelativePath,
                link.Target.Status, link.Target.Sha256, link.Target.PayloadSha256, link.Target.ByteCount,
                link.Target.MetadataOnly,
                pathReferenceCount = link.RelativePath == null ? 0 : paths[link.RelativePath],
                payloadReferenceCount = link.Target.PayloadSha256 == null ? 0 : payloads[link.Target.PayloadSha256]
            }).ToArray()
        };
    });

    private static List<LinkOccurrence> ParseLinks(byte[] xml, CancellationToken token)
    {
        var links = new List<LinkOccurrence>();
        var ids = new string?[LinksDepthLimit];
        var pending = new Stack<PendingLink>();
        using var buffer = new MemoryStream(xml, writable: false);
        using var reader = XmlReader.Create(buffer, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = LinksXmlLimit,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        });
        try
        {
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                int depth = reader.Depth;
                if (depth >= LinksDepthLimit)
                    throw new McpException("OSD_LINKS_XML_DEPTH");
                if (reader.NodeType == XmlNodeType.Element)
                {
                    ids[depth] = reader.GetAttribute("ID");
                    if (reader.LocalName != "ImageFile") continue;
                    if (links.Count == LinksCountLimit)
                        throw new McpException("OSD_LINKS_COUNT_LIMIT");

                    string[] nodePath = ids.Take(depth).OfType<string>().Where(id => id.Length > 0).ToArray();
                    string? reference = reader.GetAttribute("DefaultValue");
                    if (reference == null && !reader.IsEmptyElement)
                        pending.Push(new PendingLink(depth, links.Count, new StringBuilder()));
                    links.Add(new LinkOccurrence(nodePath, reference));
                }
                else if (pending.TryPeek(out PendingLink? link))
                {
                    if (reader.NodeType == XmlNodeType.EndElement && depth == link.Depth)
                    {
                        links[link.Index] = links[link.Index] with { Reference = link.Text.ToString().Trim() };
                        pending.Pop();
                    }
                    else if (depth == link.Depth + 1 &&
                        reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace)
                        link.Text.Append(reader.Value);
                }
            }
        }
        catch (XmlException)
        {
            throw new McpException("OSD_LINKS_XML_INVALID");
        }
        return links;
    }

    private static string? RelativeOsd(string reference)
    {
        if (reference.Length > 4096 || reference.Contains(':') ||
            !reference.EndsWith(".osd", StringComparison.OrdinalIgnoreCase))
            return null;

        string[] parts = reference.Split('/', '\\');
        if (parts.Any(part => part.Length is 0 or > 255 || part is "." or ".." ||
            part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return null;
        return string.Join('/', parts);
    }

    private static async Task<LinkTarget> ReadLinkTarget(string folder, string relative, int budget,
        CancellationToken token)
    {
        byte[] bytes;
        try
        {
            string target = LocalSnapshot.LocalPath(Path.Combine(folder, relative.Replace('/', '\\')), "OSD_LINK_PATH");
            bytes = await LocalSnapshot.Read(target, "OSD_LINK", token, budget);
        }
        catch (McpException e) when (e.Message == "OSD_LINK_TOO_LARGE")
        {
            throw new McpException("OSD_LINKS_BYTE_LIMIT");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException ||
            e is McpException { Message: "OSD_LINK_NOT_FOUND" })
        {
            return new LinkTarget("missing");
        }
        catch (McpException e) when (e.Message == "OSD_LINK_PATH")
        {
            return new LinkTarget("invalid_path");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException ||
            e is McpException { Message: "OSD_LINK_READ_FAILED" })
        {
            return new LinkTarget("read_failed");
        }

        try
        {
            var summary = OsdExchange.Read(bytes, token, out _);
            return new LinkTarget(summary.metadataOnly ? "metadata_only" : "ok", summary.sha256,
                summary.payloadSha256, bytes.Length, summary.metadataOnly);
        }
        catch (InvalidDataException)
        {
            return new LinkTarget("invalid_osd", Hash(bytes), ByteCount: bytes.Length);
        }
    }
}
