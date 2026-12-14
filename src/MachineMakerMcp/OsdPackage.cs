using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public sealed record OsdPackageItem(string Path, string SourceSha256, bool AllowEmptyAxis = false);

public static partial class OsdTools
{
    private sealed record PackageEntry(string NodeId, string File, string Sha256, string Status,
        double[] MatrixRowMajor);
    private sealed record PackageNode(string Id, string? Parent, string? Name, string? Model);

    [McpServerTool(Name = "create_osd_package", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Скопировать до 64 локальных OSD в новый каталог и создать манифест mm.assembly/1 для preview_machine_layout. " +
        "Порядок и повторные вхождения сохраняются. Суммарный размер до 96 МиБ.")]
    public static Task<string> CreatePackage(
        [Description("Массив {path,sourceSha256,allowEmptyAxis}. Для OSD оси без сетки явно задайте allowEmptyAxis=true.")]
        OsdPackageItem[] items,
        [Description("mm, если миллиметры подтверждены, иначе unknown.")] string units = "unknown",
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        if (units is not ("mm" or "unknown"))
            throw new McpException("OSD_PACKAGE_UNITS");
        if (items is not { Length: >= 1 and <= 64 })
            throw new McpException("OSD_PACKAGE_ITEM_COUNT");

        const int packageLimit = 96 * 1024 * 1024;
        var entries = new PackageEntry[items.Length];
        var copies = new byte[items.Length][];
        int total = 0;
        for (int i = 0; i < items.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items[i] ?? throw new McpException("OSD_PACKAGE_ITEM");
            var bytes = await Snapshot(item.Path, item.SourceSha256, cancellationToken);
            if (bytes.Length > packageLimit - total)
                throw new McpException("OSD_PACKAGE_SIZE");
            total += bytes.Length;

            var info = OsdExchange.Read(bytes, cancellationToken, out _);
            string status;
            if (info.metadataOnly)
            {
                if (!item.AllowEmptyAxis)
                    throw new McpException("OSD_PACKAGE_EMPTY_AXIS");
                status = "EMPTY_AXIS";
            }
            else
            {
                if (info.surfaceVertices == 0)
                    throw new McpException("OSD_PACKAGE_NO_SURFACE");
                if (item.AllowEmptyAxis)
                    throw new McpException("OSD_PACKAGE_EXPECTED_EMPTY_AXIS");
                status = "ok";
            }

            entries[i] = new(
                FormattableString.Invariant($"/Items/{i}"),
                FormattableString.Invariant($"part-{i + 1:D4}.osd"),
                info.sha256, status, info.matrixRowMajor);
            copies[i] = bytes;
        }

        PackageNode[] nodes =
        [
            new("", null, null, null),
            .. entries.Select(entry => new PackageNode(entry.NodeId, "", null, entry.File))
        ];
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "mm.assembly/1",
            units,
            nodes,
            models = entries.Select(entry => new { path = entry.File, entry.Sha256, ch = "not_requested" }),
            diagnostics = Array.Empty<object>()
        }, JsonSerializerOptions.Web);
        AssemblyTools.ValidateGeneratedManifest(manifest);

        const string manifestName = "assembly.mm.json";
        string manifestSha256 = Hash(manifest);
        cancellationToken.ThrowIfCancellationRequested();
        var output = StepImageDirectory.Create(facets: true);
        try
        {
            for (int i = 0; i < entries.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Write(entries[i].File, copies[i], entries[i].Sha256);
            }

            cancellationToken.ThrowIfCancellationRequested();
            output.Write(manifestName, manifest, manifestSha256);
            cancellationToken.ThrowIfCancellationRequested();
            return new
            {
                schema = "mm.osd-package/1",
                manifestPath = Path.Combine(output.Path, manifestName),
                manifestSha256,
                units,
                entries,
                warning = "Проверьте привязки вхождений к узлам станка через preview_machine_layout.",
                camVerified = false
            };
        }
        catch
        {
            output.Cleanup();
            throw;
        }
    });
}
