using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private sealed record HolderSnaps(PackageSnap Lathe7, PackageSnap Axial11);

    private static HolderSnaps ReadHolderSnaps(JsonElement value)
    {
        const string error = "SWISS_HOLDER_SNAP_FORMAT";
        HolderSnaps selection;
        try { selection = value.Deserialize<HolderSnaps>(SwissTools.Input) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException(error); }
        if (string.IsNullOrWhiteSpace(selection.Lathe7.NodeId) || string.IsNullOrWhiteSpace(selection.Axial11.NodeId))
            throw new McpException(error);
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
        [Description("Необязательно, две точки {lathe7:{nodeId,index},axial11:{nodeId,index}}. " +
            "№7 на fixed, №11 на rotating. Индекс с нуля среди всех записей Snap исходного OSD, только SnapPoint. " +
            "Укажите без setup.holderPositionsMm. В holderSelection вернутся точки X1 и локальные координаты.")]
        JsonElement? holderSnaps = null) => Run(cancellationToken, async () =>
    {
        var selection = holderSnaps is { } picks ? ReadHolderSnaps(picks) : null;
        if (selection != null && setup.ValueKind == JsonValueKind.Object && setup.TryGetProperty("holderPositionsMm", out _))
            throw new McpException("SWISS_HOLDER_SNAP_CONFLICT");
        var manual = SwissTools.CalculateManualB(setup);
        var (_, document, models) = await ReadPackage(path, manifestSha256, "assembly-zero",
            cancellationToken, sampleSnaps: true,
            selectedSnaps: selection is null ? null : [selection.Lathe7, selection.Axial11]);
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

        // Preview points are already in X1. Place an extra local point once for the requested occurrence.
        double[] Point(PackageSnap pick, string branch)
        {
            var part = placements.SingleOrDefault(p => p.nodeId == pick.NodeId);
            if (part is null || part.branch != branch || pick.Index < 0 || pick.Index >= part.SnapCount)
                throw new McpException("SWISS_HOLDER_SNAP_SOURCE");
            var snap = pick.Index < part.SnapPreview.Length
                ? part.SnapPreview[pick.Index]
                : models[part.Model!].ExtraPoints?.GetValueOrDefault(pick.Index)?.Place(part.matrixRowMajor);
            if (snap is not { opcode: 8, geometry: OsdSnapRecord.PointGeometry point })
                throw new McpException("SWISS_HOLDER_SNAP_SOURCE");
            return point.position;
        }

        var points = new SwissTools.HolderPoints("X1", "mm",
            Point(selection.Lathe7, "fixed"), Point(selection.Axial11, "rotating"));
        var localization = SwissTools.LocalizeHolderPoints(setup, points);
        var response = JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web)!.AsObject();
        response["holderSelection"] = JsonSerializer.SerializeToNode(
            new { holderSnaps = selection, points, localization }, JsonSerializerOptions.Web);
        return response;
    });
}
