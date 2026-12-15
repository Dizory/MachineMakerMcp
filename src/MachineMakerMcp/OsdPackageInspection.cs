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
        var (manifestPath, document, models) = await ReadPackage(path, manifestSha256, placementFrame,
            cancellationToken);
        var entries = document.Nodes.Where(node => node.Model != null).Select(node =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var model = models[node.Model!];
            var info = model.Info;
            return new
            {
                nodeId = node.Id, node.Parent, node.Name, file = node.Model, info.sha256,
                info.matrixRowMajor, info.metadataOnly, info.surfaceVertices, info.snapCount, model.Snaps,
                model.Status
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

    private sealed record PackageSnap(string NodeId, int Index);

    private sealed record PackageModel(OsdExchange.Summary Info, OsdSnaps.Summary Snaps,
        List<OsdSnaps.Sample>? Samples, byte[]? Snapshot, IReadOnlyDictionary<int, OsdSnaps.Sample?>? ExtraPoints)
    {
        internal string Status => Info.metadataOnly ? "METADATA_ONLY" : Info.surfaceVertices == 0 ? "NO_SURFACE" : "ok";
    }

    private static async Task<(string Path, AssemblyTools.Manifest Document, Dictionary<string, PackageModel> Models)>
        ReadPackage(string path, string manifestSha256, string? placementFrame, CancellationToken cancellationToken,
            bool sampleSnaps = false, bool keepSnapshots = false, PackageSnap[]? selectedSnaps = null)
    {
        if (string.IsNullOrEmpty(path) || !path.EndsWith(".mm.json", StringComparison.OrdinalIgnoreCase))
            throw new McpException("ASSEMBLY_PATH");
        var manifestPath = LocalSnapshot.LocalPath(path, "ASSEMBLY_PATH");
        var manifest = await LocalSnapshot.Read(manifestPath, "ASSEMBLY", cancellationToken);
        var document = AssemblyTools.ParsePinnedManifest(manifest, manifestSha256);
        ValidatePackageFrame(document.Units, placementFrame);
        if (document.Models.Any(model => model.Sha256 == null))
            throw new McpException("OSD_PACKAGE_HASH_REQUIRED");

        // Resolve occurrence IDs only against the pinned manifest. Shared files need one copy per index.
        var extra = new Dictionary<string, Dictionary<int, OsdSnaps.Sample?>>(StringComparer.Ordinal);
        foreach (var pick in selectedSnaps ?? [])
        {
            if (pick.Index < 0 || (sampleSnaps && pick.Index < OsdSnaps.DefaultPreviewLimit)) continue;
            var file = document.Nodes.FirstOrDefault(n => n.Id == pick.NodeId)?.Model;
            if (file is null) continue;
            if (!extra.TryGetValue(file, out var points)) extra[file] = points = [];
            points.TryAdd(pick.Index, null);
        }

        // A shared file is verified once. Retain the checked bytes only when creating new images.
        var directory = Path.GetDirectoryName(manifestPath)!;
        var models = new Dictionary<string, PackageModel>(StringComparer.Ordinal);
        int total = 0;
        foreach (var model in document.Models)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = await Snapshot(Path.Combine(directory, model.Path), model.Sha256, cancellationToken);
            if (bytes.Length > PackageLimit - total) throw new McpException("OSD_PACKAGE_SIZE");
            total += bytes.Length;
            var info = OsdExchange.Read(bytes, cancellationToken, out int offset);
            List<OsdSnaps.Sample>? samples = sampleSnaps ? [] : null;
            extra.TryGetValue(model.Path, out var points);
            var snaps = OsdSnaps.Scan(bytes, offset, info, cancellationToken, samples: samples, extraPoints: points);
            models.Add(model.Path, new(info, snaps, samples, keepSnapshots ? bytes : null, points));
        }

        return (manifestPath, document, models);
    }
}
