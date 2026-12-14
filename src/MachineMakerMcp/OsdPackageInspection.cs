using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "inspect_osd_package", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Повторно открыть локальный пакет mm.assembly/1 без MachineMaker и без layout. " +
        "Проверить SHA-256 исходных байтов манифеста и всех OSD. Вернуть узлы, Matrix и Snap по вхождениям. " +
        "METADATA_ONLY не разрешает пустую ось автоматически. Система координат из хеша не определяется.")]
    public static Task<string> InspectPackage(
        [Description("Полный локальный путь к *.mm.json. Модели должны лежать рядом или в подкаталогах.")]
        string path,
        [Description("Сохранённый SHA-256 манифеста, 64 строчные шестнадцатеричные цифры.")]
        string manifestSha256,
        [Description(FrameDescription)] string? placementFrame = null,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        if (string.IsNullOrEmpty(path) || !path.EndsWith(".mm.json", StringComparison.OrdinalIgnoreCase))
            throw new McpException("ASSEMBLY_PATH");
        var manifestPath = LocalSnapshot.LocalPath(path, "ASSEMBLY_PATH");
        var manifest = await LocalSnapshot.Read(manifestPath, "ASSEMBLY", cancellationToken);
        var document = AssemblyTools.ParsePinnedManifest(manifest, manifestSha256);
        ValidatePackageFrame(document.Units, placementFrame);
        if (document.Models.Any(model => model.Sha256 == null))
            throw new McpException("OSD_PACKAGE_HASH_REQUIRED");

        // A shared file is verified once. Only its summaries are retained between reads.
        var directory = Path.GetDirectoryName(manifestPath)!;
        var models = new Dictionary<string, (OsdExchange.Summary Info, OsdSnaps.Summary Snaps)>(StringComparer.Ordinal);
        int total = 0;
        foreach (var model in document.Models)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = await Snapshot(Path.Combine(directory, model.Path), model.Sha256, cancellationToken);
            if (bytes.Length > PackageLimit - total) throw new McpException("OSD_PACKAGE_SIZE");
            total += bytes.Length;
            var info = OsdExchange.Read(bytes, cancellationToken, out int offset);
            models.Add(model.Path, (info, OsdSnaps.Scan(bytes, offset, info, cancellationToken)));
        }

        // Parent links describe the assembly tree, not additional image transforms.
        var entries = document.Nodes.Where(node => node.Model != null).Select(node =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (info, snaps) = models[node.Model!];
            return new
            {
                nodeId = node.Id, node.Parent, node.Name, file = node.Model, info.sha256,
                info.matrixRowMajor, info.metadataOnly, info.surfaceVertices, info.snapCount, snaps,
                status = info.metadataOnly ? "METADATA_ONLY" : info.surfaceVertices == 0 ? "NO_SURFACE" : "ok"
            };
        }).ToArray();
        var plans = PackagePlans(document.Units, placementFrame,
            entries.Select(entry => new AssemblyTools.Placement(entry.nodeId, entry.matrixRowMajor)));
        return new
        {
            schema = "mm.osd-package-inspection/1", manifestPath, manifestSha256, document.Units,
            document.Nodes, document.Models, document.Diagnostics, entries, placementFrame,
            plans.Poses, plans.BasePoses, plans.AssemblyPoses,
            warning = "Проверьте назначение узлов. Для разрешённых пустых осей явно укажите allowEmptyAxes при экспорте.",
            camVerified = false, motionChecked = false, chChecked = false
        };
    });
}
