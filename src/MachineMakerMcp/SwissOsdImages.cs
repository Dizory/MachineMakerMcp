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
        CancellationToken cancellationToken = default) => Run(cancellationToken, () =>
            PublishSwissPair(path, manifestSha256, setup, assemblyToX1, bindings, false, null, null, null, cancellationToken));

    [McpServerTool(Name = "assemble_swiss_osd_package", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Собрать временный Swiss Type A (X2 - Y) из двух частей головки, с возможностью добавить " +
        "модели шпинделей, основания и линейных осей. " +
        "MachineCore создаёт и читает каркас с контрольными моделями. Ваши модели размещаются отдельно в C#. " +
        "Поле auditArguments содержит стартовые параметры audit_machine_files при наличии тел. " +
        "Финальный комплект XML и OSD не проверен в MachineCore, редакторе и CAM.")]
    public static Task<string> AssembleSwissOsdPackage(
        [Description("Локальный путь к *.mm.json из create_osd_package.")] string path,
        [Description("SHA-256 исходных байтов манифеста.")] string manifestSha256,
        [Description("Углы и размеры как в create_swiss_osd_draft.")] JsonElement setup,
        [Description("Поза сборки при равных углах, frame=X1, units=mm, matrixRowMajor.")] JsonElement assemblyToX1,
        [Description("Две привязки {nodeId,branch}, одна fixed и одна rotating.")] JsonElement bindings,
        [Description("Необязательная таблица осей для сравнения с каркасом. Массив объектов с полями role, " +
            "parentRole, axis, connection, directionInBaseAtHome (единичный вектор из трёх чисел), units, " +
            "min, max, limitsEnabled, control. Дополнительно можно проверить home и design в единицах оси, " +
            "scale и inverted. Строка с role=Y2 включает проверку отдельной ветви Y2. " +
            "Расхождения в axisComparison не меняют сборку.")] JsonElement? expectedAxes = null,
        [Description("Две дополнительные OSD-модели, по одной для C1 и C2. Массив объектов " +
            "{axis,path,sourceSha256,frame,units,allowEmptyAxis?}. Matrix уже в локальной системе оси, " +
            "frame=axis-local, units=mm. Для пустой оси задайте allowEmptyAxis=true.")] JsonElement? spindleImages = null,
        [Description("Дополнительные модели для Base, X2, Y1, Y2, Z1, Z2. От 1 до 6 объектов " +
            "{role,path,sourceSha256,frame,units,allowEmptyAxis?} с разными ролями. " +
            "Matrix в локальной системе узла, frame=node-local, units=mm.")] JsonElement? nodeImages = null,
        CancellationToken cancellationToken = default) => Run(cancellationToken, () =>
            PublishSwissPair(path, manifestSha256, setup, assemblyToX1, bindings, true, expectedAxes, spindleImages,
                nodeImages, cancellationToken));

    private static async Task<object> PublishSwissPair(string path, string manifestSha256, JsonElement setup,
        JsonElement assemblyToX1, JsonElement bindings, bool assemble, JsonElement? expectedAxes,
        JsonElement? spindleImages, JsonElement? nodeImages, CancellationToken cancellationToken)
    {
        const string pairError = "SWISS_OSD_PAIR_REQUIRED";
        var spec = expectedAxes is { } rows ? SwissAxisComparison.Parse(rows) : null;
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
                p.NodeId, p.Branch, p.ParentId, model = (assemble ? "Images/" : "") + p.ParentId + ".osd",
                sourceModel = p.Model,
                sourceOsdSha256 = p.Sha256, sha256 = Hash(copies[index]), p.LocalMatrixRowMajor,
                source.Info.snapCount, source.Status,
                snaps = new { source.Snaps.Points, source.Snaps.Lines, source.Snaps.Arcs, source.Snaps.RawSha256 }
            };
        }).ToArray();

        cancellationToken.ThrowIfCancellationRequested();
        SpindleImage[] spindles = spindleImages is { } input ? await ReadSpindleImages(input, cancellationToken) : [];
        SpindleImage[] nodes = nodeImages is { } extra ? await ReadSwissNodeImages(extra, cancellationToken) : [];
        string[] roles = nodes.Select(n => n.Axis).ToArray();
        bool includeSpindles = spindles.Length != 0;
        var frame = assemble
            ? await SwissWorker.CreateSkeleton(setup, includeSpindles, roles, spec?.IncludesY2 == true, cancellationToken)
            : null;
        var comparison = spec?.Compare(frame!.ReadBack.KinematicChains!);
        cancellationToken.ThrowIfCancellationRequested();
        var output = StepImageDirectory.Create();
        StepImageDirectory? subfolder = null;
        try
        {
            if (frame != null) subfolder = output.CreateImagesFolder();
            for (int i = 0; i < images.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (subfolder ?? output).Write(images[i].ParentId + ".osd", copies[i], images[i].sha256);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (frame != null)
            {
                string xml = frame.Id + ".xml";
                output.Write(xml, frame.Xml, frame.XmlSha256);
                var placed = new Dictionary<string, byte[]>(StringComparer.Ordinal)
                {
                    [images[0].ParentId] = copies[0], [images[1].ParentId] = copies[1]
                };
                foreach (var local in spindles.Concat(nodes))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string stem = SwissImageNodes.Stem(local.Axis);
                    subfolder!.Write(stem + ".osd", local.Bytes, local.Sha256);
                    placed.Add(stem, local.Bytes);
                }
                var inventory = await SwissOutput.Verify(output.Path, frame.Id, frame.Guid, frame.ReadBack.EditorVersion,
                    frame.Initial, frame.Design, frame.Center, frame.Thickness, placed, cancellationToken, frame.Holders,
                    includeSpindles, roles);
                // Unlike the native writer, this path must not round even the last bit of Matrix.
                if (inventory.Files.Single(f => f.Path == xml).Sha256 != frame.XmlSha256 ||
                    images.Any(image => inventory.Files.Single(f => f.Path == image.model).Sha256 != image.sha256) ||
                    spindles.Concat(nodes).Any(s => inventory.Files.Single(f =>
                        f.Path == $"Images/{SwissImageNodes.Stem(s.Axis)}.osd").Sha256 != s.Sha256))
                    throw new McpException("SWISS_ASSEMBLY_MISMATCH");
                cancellationToken.ThrowIfCancellationRequested();
                string xmlPath = Path.Combine(output.Path, xml);
                var auditArguments = SwissAuditArguments.Create(xmlPath, frame.XmlSha256,
                    frame.ReadBack.KinematicChains!, images.Select(i => (i.ParentId, i.sha256, i.Status))
                        .Concat(spindles.Concat(nodes).Select(i => (i.ParentId, i.Sha256, i.Status))));
                var result = new
                {
                    schema = "mm.swiss-osd-assembly/1", template = "Type A (X2 - Y)", units = "mm",
                    manifestSha256, directory = output.Path, temporary = true, frame.Id, frame.Guid,
                    xmlPath, frame.ReadBack.EditorVersion, auditArguments,
                    images, inventory, document.Diagnostics,
                    skeleton = new
                    {
                        manifestSha256 = SwissOsdDraft.ManifestPin, frame.XmlSha256,
                        machineCoreVerified = true, frame.ReadBack.KinematicChains, frame.ReadBack.HolderReadback
                    },
                    machineCoreVerified = false, editorVerified = false, camVerified = false,
                    motionChecked = false, chChecked = false
                };
                if (comparison == null && !includeSpindles && nodes.Length == 0) return result;
                var response = JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web)!.AsObject();
                if (comparison != null)
                    response["axisComparison"] = JsonSerializer.SerializeToNode(comparison, JsonSerializerOptions.Web);
                if (includeSpindles)
                    response["spindleImages"] = JsonSerializer.SerializeToNode(spindles.Select(s => new
                    {
                        s.Axis, s.ParentId, model = $"Images/Axis{s.Axis}.osd",
                        frame = "axis-local", units = "mm", sourceSha256 = s.Sha256, s.Sha256,
                        s.LocalMatrixRowMajor, s.Status, s.SnapCount
                    }), JsonSerializerOptions.Web);
                if (nodes.Length != 0)
                    response["nodeImages"] = JsonSerializer.SerializeToNode(nodes.Select(n => new
                    {
                        role = n.Axis, n.ParentId,
                        model = $"Images/{SwissImageNodes.Stem(n.Axis)}.osd",
                        frame = "node-local", units = "mm", sourceSha256 = n.Sha256, n.Sha256,
                        n.LocalMatrixRowMajor, n.Status, n.SnapCount
                    }), JsonSerializerOptions.Web);
                return response;
            }
            return new
            {
                schema = "mm.swiss-osd-images/1", template = "Type A (X2 - Y)", units = "mm",
                manifestSha256, directory = output.Path, temporary = true, images, document.Diagnostics,
                machineCoreVerified = false, camVerified = false, motionChecked = false, chChecked = false
            };
        }
        catch
        {
            subfolder?.Cleanup();
            output.Cleanup();
            throw;
        }
    }
}
