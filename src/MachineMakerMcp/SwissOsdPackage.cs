using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "preview_swiss_osd_package", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Статическая поза неподвижной и поворотной частей ручной B для Swiss Type A (X2 - Y). " +
        "Подавайте исходный пакет mm.assembly/1 в мм при равных углах. Matrix каждого OSD задаёт позу " +
        "в assembly-zero. До 256 вхождений, первые восемь Snap каждого в системе X1. Без записи и запуска CAM.")]
    public static Task<string> PreviewSwissOsdPackage(string path, string manifestSha256,
        [Description("Как в preview_swiss_manual_b. initialDeg, designDeg, centerInX1Mm, thicknessMm.")] JsonElement setup,
        [Description("Объект frame=X1, units=mm, matrixRowMajor из assembly-zero в X1 при равных углах.")]
        JsonElement assemblyToX1,
        [Description("Массив {nodeId,branch} по всем вхождениям с OSD. branch равна fixed или rotating.")]
        JsonElement bindings, CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        var manual = SwissTools.CalculateManualB(setup);
        var (_, document, models) = await ReadPackage(path, manifestSha256, "assembly-zero",
            cancellationToken, sampleSnaps: true);
        var occurrences = document.Nodes.Where(n => n.Model != null).ToArray();
        if (occurrences.Length > 256) throw new McpException("OSD_PACKAGE_ITEM_COUNT");
        var place = SwissTools.BindOsdPoses(manual, assemblyToX1, bindings, occurrences.Select(n => n.Id).ToArray());
        var placements = occurrences.Select(node =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var model = models[node.Model!];
            var info = model.Info;
            var (branch, neutral, current) = place(node.Id, info.matrixRowMajor);
            var preview = model.Samples!.Select(sample => sample.Place(current)).ToArray();
            return new
            {
                nodeId = node.Id, node.Name, node.Model, info.sha256, branch,
                parentId = branch == "fixed" ? "AxisX1" : "AxisB",
                neutralMatrixRowMajor = neutral, matrixRowMajor = current, model.Status,
                info.snapCount, snapPreview = preview, hasMoreSnaps = preview.Length < info.snapCount
            };
        }).ToArray();
        return new
        {
            schema = "mm.swiss-osd-package/1", template = "Type A (X2 - Y)", frame = "X1", units = "mm",
            manifestSha256, manual.EffectiveDeg, manual.AxisB, placements, document.Diagnostics,
            camVerified = false, motionChecked = false, chChecked = false
        };
    });
}
