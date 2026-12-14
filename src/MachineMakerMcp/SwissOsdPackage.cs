using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private const string HolderSnapDescription = "Необязательно, две точки {lathe7:{nodeId,index},axial11:{nodeId,index}}. " +
        "№7 на fixed, №11 на rotating. Индекс с нуля среди всех записей Snap исходного OSD, только SnapPoint. " +
        "Укажите без setup.holderPositionsMm. В holderSelection вернутся точки X1 и локальные координаты.";
    private sealed record HolderSnaps(PackageSnap Lathe7, PackageSnap Axial11)
    {
        internal PackageSnap[] Picks => [Lathe7, Axial11];
    }
    private sealed record HolderOccurrence(string NodeId, string Branch, string ParentId, PackageModel Model,
        double[] ToX1, OsdSnaps.Snap[]? Preview = null);
    private sealed record ImageSnap(string ParentId, int Index);

    private static HolderSnaps? ReadHolderSnaps(JsonElement? input, JsonElement setup)
    {
        if (input is not { } value) return null;
        const string error = "SWISS_HOLDER_SNAP_FORMAT";
        HolderSnaps selection;
        try { selection = value.Deserialize<HolderSnaps>(SwissTools.Input) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException(error); }
        if (string.IsNullOrWhiteSpace(selection.Lathe7.NodeId) || string.IsNullOrWhiteSpace(selection.Axial11.NodeId))
            throw new McpException(error);
        if (setup.ValueKind == JsonValueKind.Object && setup.TryGetProperty("holderPositionsMm", out _))
            throw new McpException("SWISS_HOLDER_SNAP_CONFLICT");
        return selection;
    }

    [McpServerTool(Name = "preview_swiss_osd_package", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Статическая поза неподвижной и поворотной частей ручной B для Swiss Type A (X2 - Y). " +
        "Подавайте исходный пакет mm.assembly/1 в мм при равных углах. Matrix каждого OSD задаёт позу " +
        "в assembly-zero. До 256 вхождений, первые восемь Snap каждого в системе X1. Без записи и запуска CAM.")]
    public static Task<string> PreviewSwissOsdPackage(string path, string manifestSha256,
        [Description("Как в preview_swiss_manual_b. initialDeg, designDeg, centerInX1Mm, thicknessMm.")] JsonElement setup,
        [Description("Объект frame=X1, units=mm, matrixRowMajor из assembly-zero в X1 при равных углах.")]
        JsonElement assemblyToX1,
        [Description("Массив {nodeId,branch} по всем вхождениям с OSD. branch равна fixed или rotating.")]
        JsonElement bindings, CancellationToken cancellationToken = default,
        [Description(HolderSnapDescription)]
        JsonElement? holderSnaps = null) => Run(cancellationToken, async () =>
    {
        var selection = ReadHolderSnaps(holderSnaps, setup);
        var manual = SwissTools.CalculateManualB(setup);
        var (_, document, models) = await ReadPackage(path, manifestSha256, "assembly-zero",
            cancellationToken, sampleSnaps: true, selectedSnaps: selection?.Picks);
        var occurrences = document.Nodes.Where(n => n.Model != null).ToArray();
        if (occurrences.Length > 256) throw new McpException("OSD_PACKAGE_ITEM_COUNT");
        var place = SwissTools.BindOsdPoses(manual, assemblyToX1, bindings, occurrences.Select(n => n.Id).ToArray());
        var placements = occurrences.Select(node =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var model = models[node.Model!];
            var info = model.Info;
            var (branch, neutral, current) = place(node.Id, info.matrixRowMajor);
            var preview = OsdSnaps.PlacePreview(model.Samples!, info.snapCount, current);
            return new
            {
                nodeId = node.Id, node.Name, node.Model, info.sha256, branch,
                parentId = branch == "fixed" ? "AxisX1" : "AxisB",
                neutralMatrixRowMajor = neutral, matrixRowMajor = current, model.Status,
                preview.SnapCount, preview.SnapPreview, preview.HasMoreSnaps
            };
        }).ToArray();
        var result = new
        {
            schema = "mm.swiss-osd-package/1", template = "Type A (X2 - Y)", frame = "X1", units = "mm",
            manifestSha256, manual.EffectiveDeg, manual.AxisB, placements, document.Diagnostics,
            camVerified = false, motionChecked = false, chChecked = false
        };
        if (selection is null) return result;

        var holders = ResolveHolderSnaps(setup, selection, placements.Select(p =>
            new HolderOccurrence(p.nodeId, p.branch, p.parentId, models[p.Model!], p.matrixRowMajor, p.SnapPreview)),
            includeImageMapping: false);
        var response = JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web)!.AsObject();
        response["holderSelection"] = JsonSerializer.SerializeToNode(holders, JsonSerializerOptions.Web);
        return response;
    });

    private static object ResolveHolderSnaps(JsonElement setup, HolderSnaps selection,
        IEnumerable<HolderOccurrence> occurrences, bool includeImageMapping)
    {
        // Grouping retains manifest order and all Snap types, including repeated source files.
        var parts = occurrences.ToArray();
        (double[] Position, ImageSnap Image) Point(PackageSnap pick, string branch)
        {
            int offset = 0;
            foreach (var part in parts)
            {
                if (part.Branch != branch) continue;
                if (part.NodeId != pick.NodeId)
                {
                    offset = checked(offset + part.Model.Info.snapCount);
                    continue;
                }
                if (pick.Index < 0 || pick.Index >= part.Model.Info.snapCount) break;
                // Preview points are already in X1. Place a local sample only once per occurrence.
                var snap = part.Preview is { } preview && pick.Index < preview.Length
                    ? preview[pick.Index]
                    : part.Model.ExtraPoints?.GetValueOrDefault(pick.Index)?.Place(part.ToX1);
                if (snap is not { opcode: 8, geometry: OsdSnapRecord.PointGeometry point }) break;
                return (point.position, new(part.ParentId, checked(offset + pick.Index)));
            }
            throw new McpException("SWISS_HOLDER_SNAP_SOURCE");
        }

        var lathe = Point(selection.Lathe7, "fixed");
        var axial = Point(selection.Axial11, "rotating");
        var points = new SwissTools.HolderPoints("X1", "mm", lathe.Position, axial.Position);
        var localization = SwissTools.LocalizeHolderPoints(setup, points, out var rounded);
        if (!includeImageMapping) return new { holderSnaps = selection, points, localization };
        var candidate = rounded is null ? null : JsonSerializer.SerializeToNode(setup)!.AsObject();
        if (candidate != null)
            candidate["holderPositionsMm"] = JsonSerializer.SerializeToNode(rounded, JsonSerializerOptions.Web);
        return new
        {
            holderSnaps = selection, points, localization,
            imageSnaps = new { lathe7 = lathe.Image, axial11 = axial.Image }, setup = candidate
        };
    }
}
