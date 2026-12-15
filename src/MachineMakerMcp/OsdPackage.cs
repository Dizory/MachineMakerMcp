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
    private const int PackageLimit = 96 * 1024 * 1024;
    private const string FrameDescription =
        "Задайте только при известных итоговых системах координат и units=mm. " +
        "node-local возвращает poses в локальных системах назначенных узлов, Base — basePoses для localize_milling_poses, " +
        "assembly-zero — assemblyPoses для localize_assembly_poses. Без поля план поз не формируется.";

    private static void ValidatePackageFrame(string units, string? frame)
    {
        if (units is not ("mm" or "unknown") || (frame != null && units != "mm"))
            throw new McpException("OSD_PACKAGE_UNITS");
        if (frame is not (null or "node-local" or "Base" or "assembly-zero"))
            throw new McpException("OSD_PACKAGE_FRAME");
    }

    private static (object? Poses, object? BasePoses, object? AssemblyPoses) PackagePlans(
        string units, string? frame, IEnumerable<AssemblyTools.Placement> items)
    {
        if (frame == null) return (null, null, null);
        var placements = items.ToArray();
        if (placements.Any(p => !AssemblyTools.IsRigid(p.MatrixRowMajor)))
            throw new McpException("OSD_SOURCE_MATRIX");
        return frame switch
        {
            "node-local" => (new { units, placements }, null, null),
            "Base" => (null, new { units, frame, placements }, null),
            "assembly-zero" => (null, null, new { units, frame, placements }),
            _ => throw new McpException("OSD_PACKAGE_FRAME")
        };
    }

    private static string PackageNodeId(int i) => FormattableString.Invariant($"/Items/{i}");
    private static string PackageFile(int i) => FormattableString.Invariant($"part-{i + 1:D4}.osd");

    private static byte[] PackageManifest(string units, string[] hashes)
    {
        AssemblyTools.Node[] nodes =
        [
            new("", null, null, null),
            .. hashes.Select((_, i) => new AssemblyTools.Node(PackageNodeId(i), "", null, PackageFile(i)))
        ];
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "mm.assembly/1",
            units,
            nodes,
            models = hashes.Select((sha256, i) => new { path = PackageFile(i), sha256, ch = "not_requested" }),
            diagnostics = Array.Empty<object>()
        }, JsonSerializerOptions.Web);
        AssemblyTools.ValidateGeneratedManifest(manifest);
        return manifest;
    }

    [McpServerTool(Name = "create_osd_package", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Собрать до 64 локальных OSD в новый каталог и создать манифест mm.assembly/1 для preview_machine_layout. " +
        "Для customHead возьмите два OSD в мм в общей системе сборки, передайте manifestPath как path и manifestSha256 без изменений. " +
        "Каждое вхождение можно независимо повернуть и перенести с сохранением Snap. Суммарный размер до 96 МиБ.")]
    public static Task<string> CreatePackage(
        [Description("Массив {path,sourceSha256,allowEmptyAxis?,deltaRowMajor?}. Для пустой оси явно задайте allowEmptyAxis=true. " +
            "Необязательная жёсткая матрица 4×4 по строкам действует слева на исходную Matrix в единицах OSD. " +
            "В matrixRowMajor ответа эта дельта уже учтена.")]
        OsdPackageItem[] items,
        [Description("mm, если миллиметры подтверждены, иначе unknown.")] string units = "unknown",
        [Description(FrameDescription)] string? placementFrame = null,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        ValidatePackageFrame(units, placementFrame);
        if (items is not { Length: >= 1 and <= 64 })
            throw new McpException("OSD_PACKAGE_ITEM_COUNT");

        var entries = new PackageEntry[items.Length];
        var copies = new byte[items.Length][];
        int total = 0;
        for (int i = 0; i < items.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items[i] ?? throw new McpException("OSD_PACKAGE_ITEM");
            var bytes = await Snapshot(item.Path, item.SourceSha256, cancellationToken);
            if (bytes.Length > PackageLimit - total)
                throw new McpException("OSD_PACKAGE_SIZE");
            total += bytes.Length;

            // Every occurrence starts from its pinned source, even when the path repeats.
            OsdExchange.Summary info;
            if (item.DeltaRowMajor is { } delta)
                bytes = OsdRigid.Apply(bytes, delta, cancellationToken, out info);
            else
                info = OsdExchange.Read(bytes, cancellationToken, out _);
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

            entries[i] = new(PackageNodeId(i), PackageFile(i),
                info.sha256, status, info.matrixRowMajor, item.SourceSha256,
                item.DeltaRowMajor != null, info.snapCount);
            copies[i] = bytes;
        }

        // The frame is an explicit declaration about the output coordinates. It does not
        // imply a machine offset or a second transformation of the model.
        var plans = PackagePlans(units, placementFrame,
            entries.Select(entry => new AssemblyTools.Placement(entry.NodeId, entry.MatrixRowMajor)));
        byte[] manifest = PackageManifest(units, entries.Select(entry => entry.Sha256).ToArray());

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
                plans.Poses, plans.BasePoses, plans.AssemblyPoses,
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
