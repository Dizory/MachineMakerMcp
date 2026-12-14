using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "create_swiss_osd_images", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Подготовить AxisX1.osd и AxisB.osd для Swiss Type A (X2 - Y) в новом временном каталоге. " +
        "Ровно два вхождения с OSD в mm.assembly/1, исходные позы в assembly-zero, мм. " +
        "Сохраняет Snap и пустые модели. Локальная Matrix уже записана. Без XML, MachineCore и CAM.")]
    public static Task<string> CreateSwissOsdImages(
        [Description("Локальный путь к *.mm.json. Для всех моделей нужен SHA-256.")] string path,
        [Description("SHA-256 исходных байтов манифеста.")] string manifestSha256,
        [Description("Углы и размеры как в preview_swiss_manual_b.")] JsonElement setup,
        [Description("Поза сборки при равных углах, frame=X1, units=mm, matrixRowMajor.")] JsonElement assemblyToX1,
        [Description("Две привязки {nodeId,branch}, одна fixed и одна rotating.")] JsonElement bindings,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        const string pairError = "SWISS_OSD_PAIR_REQUIRED";
        var (_, document, models) = await ReadPackage(path, manifestSha256, "assembly-zero",
            cancellationToken, keepSnapshots: true);
        var parts = document.Nodes.Where(n => n.Model != null).Select(n =>
            new SwissTools.StepPart(n.Id, n.Model!, models[n.Model!].Info.sha256, [])).ToArray();
        if (parts.Length != 2) throw new McpException(pairError);
        var matrices = parts.Select(p => models[p.Model].Info.matrixRowMajor).ToArray();
        var plan = SwissTools.BuildOsdLocalPlan(setup, assemblyToX1, bindings, parts, matrices);
        if (plan.Placements[0].ParentId == plan.Placements[1].ParentId) throw new McpException(pairError);

        // Key by occurrence, not by source path. Two occurrences can share one source snapshot.
        var copies = plan.Placements.Select(p =>
            OsdRigid.SetPose(models[p.Model].Snapshot!, p.LocalMatrixRowMajor, cancellationToken)).ToArray();
        var images = plan.Placements.Select((p, index) =>
        {
            var source = models[p.Model];
            return new
            {
                p.NodeId, p.Branch, p.ParentId, model = p.ParentId + ".osd", sourceModel = p.Model,
                sourceOsdSha256 = p.Sha256, sha256 = Hash(copies[index]), p.LocalMatrixRowMajor,
                source.Info.snapCount, source.Status,
                snaps = new { source.Snaps.Points, source.Snaps.Lines, source.Snaps.Arcs, source.Snaps.RawSha256 }
            };
        }).ToArray();

        cancellationToken.ThrowIfCancellationRequested();
        var output = StepImageDirectory.Create();
        try
        {
            for (int i = 0; i < images.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Write(images[i].model, copies[i], images[i].sha256);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new
            {
                schema = "mm.swiss-osd-images/1", template = "Type A (X2 - Y)", units = "mm",
                manifestSha256, directory = output.Path, temporary = true, images, document.Diagnostics,
                machineCoreVerified = false, camVerified = false, motionChecked = false, chChecked = false
            };
        }
        catch
        {
            output.Cleanup();
            throw;
        }
    });
}
