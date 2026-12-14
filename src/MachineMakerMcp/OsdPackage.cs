using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public sealed record OsdPackageItem(string Path, string SourceSha256, bool AllowEmptyAxis = false,
    double[]? DeltaRowMajor = null);

public static partial class OsdTools
{
    private sealed record PackageEntry(string NodeId, string File, string Sha256, string Status,
        double[] MatrixRowMajor, string SourceSha256, bool DeltaApplied, int SnapCount);
    private sealed record PackageNode(string Id, string? Parent, string? Name, string? Model);

    [McpServerTool(Name = "create_osd_package", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Собрать до 64 локальных OSD в новый каталог и создать манифест mm.assembly/1 для preview_machine_layout. " +
        "Каждое вхождение можно независимо повернуть и перенести с сохранением Snap. Суммарный размер до 96 МиБ.")]
    public static Task<string> CreatePackage(
        [Description("Массив {path,sourceSha256,allowEmptyAxis?,deltaRowMajor?}. Для пустой оси явно задайте allowEmptyAxis=true. " +
            "Необязательная жёсткая матрица 4×4 по строкам действует слева на исходную Matrix в единицах OSD. " +
            "В matrixRowMajor ответа эта дельта уже учтена.")]
        OsdPackageItem[] items,
        [Description("mm, если миллиметры подтверждены, иначе unknown.")] string units = "unknown",
        [Description("Задайте только при известных итоговых системах координат и units=mm. " +
            "node-local возвращает poses в локальных системах назначенных узлов, Base — basePoses для localize_milling_poses, " +
            "assembly-zero — assemblyPoses для localize_assembly_poses. Без поля план поз не формируется.")]
        string? placementFrame = null,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        if (units is not ("mm" or "unknown") || (placementFrame != null && units != "mm"))
            throw new McpException("OSD_PACKAGE_UNITS");
        if (placementFrame is not (null or "node-local" or "Base" or "assembly-zero"))
            throw new McpException("OSD_PACKAGE_FRAME");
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

            // Every occurrence starts from its pinned source, even when the path repeats.
            OsdExchange.Summary info;
            if (item.DeltaRowMajor is { } delta)
                bytes = OsdRigid.Apply(bytes, delta, cancellationToken, out info);
            else
                info = OsdExchange.Read(bytes, cancellationToken, out _);
            if (placementFrame != null && !AssemblyTools.IsRigid(info.matrixRowMajor))
                throw new McpException("OSD_SOURCE_MATRIX");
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
                info.sha256, status, info.matrixRowMajor, item.SourceSha256,
                item.DeltaRowMajor != null, info.snapCount);
            copies[i] = bytes;
        }

        // The frame is an explicit declaration about the output coordinates. It does not
        // imply a machine offset or a second transformation of the model.
        var placements = placementFrame == null ? null : entries
            .Select(entry => new AssemblyTools.Placement(entry.NodeId, entry.MatrixRowMajor)).ToArray();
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
                placementFrame,
                poses = placementFrame == "node-local" ? new { units, placements } : null,
                basePoses = placementFrame == "Base" ? new { units, frame = placementFrame, placements } : null,
                assemblyPoses = placementFrame == "assembly-zero" ? new { units, frame = placementFrame, placements } : null,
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
