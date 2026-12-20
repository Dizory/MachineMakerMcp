using System.ComponentModel;
using System.Text;
using System.Xml;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private const int LinksXmlLimit = 4 * 1024 * 1024;
    internal const int LinksByteLimit = 256 * 1024 * 1024;
    private const int LinksDepthLimit = 64;
    private const int LinksCountLimit = 512;

    private sealed record LinkOccurrence(string[] NodePath, string? Reference, string? ParentId, string? ChReference,
        string[]? SchemaPath, int? SchemaIndex);
    private sealed record LinkTarget(string Status, string? Sha256 = null, string? PayloadSha256 = null,
        int? ByteCount = null, bool? MetadataOnly = null, int? SurfaceTriangles = null,
        ChStream.Summary? HullData = null, double[]? LocalMatrix = null, int SnapCount = 0,
        List<OsdSnaps.Sample>? SnapSamples = null, Dictionary<int, OsdSnaps.Sample?>? ExtraPoints = null,
        string? ShadeWire = null);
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
        var reader = new LinkReader(folder, cancellationToken, audit: false);
        var results = new List<LinkResult>(occurrences.Count);
        foreach (var occurrence in occurrences)
        {
            var (relative, target) = await reader.Resolve(occurrence.Reference, ".osd");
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
            schema = "mm.osd-links/1", sourceSha256 = Hash(xml), linkCount = results.Count, reader.UniqueBytes,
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

    private static List<LinkOccurrence> ParseLinks(byte[] xml, CancellationToken token, bool includeSchemaPaths = false)
    {
        var links = new List<LinkOccurrence>();
        // Kinematic templates can contain up to 128 successive mechanism joints.
        int depthLimit = includeSchemaPaths ? 144 : LinksDepthLimit;
        var ids = new string?[depthLimit];
        var names = new string[depthLimit];
        var schemas = new (int Depth, int Index)?[depthLimit];
        int nextSchema = 0, remainingPathChars = 65_536;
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
                if (depth >= depthLimit)
                    throw new McpException("OSD_LINKS_XML_DEPTH");
                if (reader.NodeType == XmlNodeType.Element)
                {
                    ids[depth] = reader.GetAttribute("ID");
                    names[depth] = reader.LocalName;
                    if (includeSchemaPaths)
                    {
                        // Keep the nearest schema per depth so empty, nested and sibling roots stay distinct.
                        bool root = reader.LocalName == "Schema" || reader.LocalName == "SCType" && ids[depth] == "Schema";
                        schemas[depth] = root ? (depth, nextSchema++) : depth == 0 ? null : schemas[depth - 1];
                    }
                    if (reader.LocalName != "ImageFile") continue;
                    if (links.Count == LinksCountLimit)
                        throw new McpException("OSD_LINKS_COUNT_LIMIT");

                    string[] nodePath = ids.Take(depth).OfType<string>().Where(id => id.Length > 0).ToArray();
                    string? reference = reader.GetAttribute("DefaultValue");
                    if (reference == null && !reader.IsEmptyElement)
                        pending.Push(new PendingLink(depth, links.Count, new StringBuilder()));
                    // Built-in Swiss axes use element names. Custom SCType nodes use explicit IDs.
                    string? parentId = depth == 0 ? null : ids[depth - 1] ?? names[depth - 1];
                    string[]? schemaPath = null;
                    if (schemas[depth] is { } schema)
                    {
                        // One long ancestor can repeat in hundreds of links. Bound the total reported path size.
                        schemaPath = new string[depth - schema.Depth];
                        for (int i = schema.Depth; i < depth; i++)
                        {
                            string part = ids[i] is { Length: > 0 } id ? id : names[i];
                            remainingPathChars -= part.Length;
                            if (remainingPathChars < 0) throw new McpException("MACHINE_SCHEMA_PATH_LIMIT");
                            schemaPath[i - schema.Depth] = part;
                        }
                    }
                    links.Add(new LinkOccurrence(nodePath, reference, parentId, reader.GetAttribute("CHFileName"),
                        schemaPath, schemas[depth]?.Index));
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

    private static string? RelativeModel(string reference, string extension)
    {
        if (reference.Length > 4096 || reference.Contains(':') ||
            !reference.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            return null;

        string[] parts = reference.Split('/', '\\');
        if (parts.Any(part => part.Length is 0 or > 255 || part is "." or ".." ||
            part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return null;
        return string.Join('/', parts);
    }

    private sealed class LinkReader(string folder, CancellationToken token, bool audit,
        ILookup<string, OsdExchange.SurfaceBounds>? projections = null,
        int snapLimit = OsdSnaps.DefaultPreviewLimit, ILookup<string, int>? selectedPoints = null)
    {
        private readonly Dictionary<string, LinkTarget> targets = new(StringComparer.OrdinalIgnoreCase);
        public int UniqueBytes { get; private set; }

        public async Task<(string? Relative, LinkTarget Target)> Resolve(string? reference, string extension)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(reference)) return (null, new("unassigned"));
            string? relative = RelativeModel(reference, extension);
            if (relative == null) return (null, new("invalid_path"));
            if (!targets.TryGetValue(relative, out var target))
            {
                var extraPoints = selectedPoints?.Contains(relative) == true
                    ? selectedPoints[relative].Distinct().ToDictionary(i => i, _ => (OsdSnaps.Sample?)null) : null;
                target = await ReadLinkTarget(folder, relative, LinksByteLimit - UniqueBytes, token, audit,
                    projections?.Contains(relative) == true ? projections[relative].ToArray() : null, snapLimit, extraPoints);
                UniqueBytes += target.ByteCount ?? 0;
                targets.Add(relative, target);
            }
            return (relative, target);
        }
    }

    private static async Task<LinkTarget> ReadLinkTarget(string folder, string relative, int budget,
        CancellationToken token, bool audit, OsdExchange.SurfaceBounds[]? projections, int snapLimit,
        Dictionary<int, OsdSnaps.Sample?>? extraPoints)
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

        bool isCh = relative.EndsWith(".ch", StringComparison.OrdinalIgnoreCase);
        try
        {
            if (isCh)
                return new LinkTarget("ok", Hash(bytes), ByteCount: bytes.Length, HullData: ChStream.Read(bytes, token));

            List<OsdSnaps.Sample>? samples = projections is not null ? [] : null;
            var summary = OsdExchange.Read(bytes, token, out int offset, samples, projections, snapLimit, extraPoints);
            if (audit && !summary.metadataOnly)
            {
                var surface = OsdSurfaceOrder.Measure(bytes, offset, summary.matrixRowMajor, token);
                string status = surface.DegenerateCount == null ? "surface_range" :
                    surface.TriangleCount == surface.DegenerateCount ? "no_surface" : "ok";
                return new LinkTarget(status, summary.sha256, summary.payloadSha256, bytes.Length, false,
                    surface.TriangleCount, LocalMatrix: summary.matrixRowMajor,
                    SnapCount: summary.snapCount, SnapSamples: samples, ExtraPoints: extraPoints,
                    ShadeWire: surface.ShadeWire);
            }
            return new LinkTarget(summary.metadataOnly ? "metadata_only" : "ok", summary.sha256,
                summary.payloadSha256, bytes.Length, summary.metadataOnly);
        }
        catch (InvalidDataException)
        {
            return new LinkTarget(isCh ? "invalid_ch" : "invalid_osd", Hash(bytes), ByteCount: bytes.Length);
        }
    }
}
