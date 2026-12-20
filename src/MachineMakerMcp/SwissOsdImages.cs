using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private const string GroupDescription = "При true от 2 до 256 вхождений, обе ветви обязательны. " +
        "По умолчанию внутри группы нужны одинаковые Matrix и заголовки, цветные треугольники с нормалями. " +
        "В обоих проходах сохраняет порядок деталей из манифеста. В ответе версии 2 см. images[].sources.";
    private const string RebaseDescription = "Только с groupByBranch=true. Разрешить разные переносы Matrix " +
        "при одной из 24 общих ориентаций вдоль осей без отражений. Перенести вершины, Box и позиции Snap " +
        "в систему первой детали ветви без округления. " +
        "Смещения в мм указаны в images[].sources[].translationToGroupMm.";
    private const string RebaseOrientationsDescription = "Только с groupByBranch=true и rebaseTranslations=true. " +
        "Разрешить произвольные жёсткие повороты Matrix. Для поворотов вне 24 осевых вершинные данные округляются до float32. " +
        "Относительные повороты в системе первой детали указаны в images[].sources[].rotationToGroupRowMajor " +
        "как девять чисел матрицы 3×3 в порядке строк.";

    private sealed record SwissImageSource(string NodeId, string SourceModel, string SourceOsdSha256,
        string Status, int SnapCount,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? TranslationToGroupMm,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? RotationToGroupRowMajor);
    private sealed record SwissBranchImage(string Branch, string ParentId, string Model, string Sha256,
        double[] LocalMatrixRowMajor, int SnapCount, string Status, object Snaps,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NodeId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceModel,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceOsdSha256,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SwissImageSource[]? Sources);

    [McpServerTool(Name = "create_swiss_osd_images", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Подготовить AxisX1.osd и AxisB.osd для Swiss Type A (X2 - Y) в новом временном каталоге. " +
        "По умолчанию два вхождения с OSD в mm.assembly/1, исходные позы в assembly-zero, мм. " +
        "Сохраняет Snap и пустые модели. Локальная Matrix уже записана. Без XML, MachineCore и CAM. " +
        "Если значения setup потеряют точность при записи XML, xmlPrecisionErrors перечислит причины. " +
        "Для расчёта OSD используются исходные значения.")]
    public static Task<string> CreateSwissOsdImages(
        [Description("Локальный путь к *.mm.json. Для всех моделей нужен SHA-256.")] string path,
        [Description("SHA-256 исходных байтов манифеста.")] string manifestSha256,
        [Description("Углы и размеры как в preview_swiss_manual_b.")] JsonElement setup,
        [Description("Поза сборки при равных углах, frame=X1, units=mm, matrixRowMajor.")] JsonElement assemblyToX1,
        [Description("Привязка {nodeId,branch} к fixed или rotating для каждого вхождения.")] JsonElement bindings,
        CancellationToken cancellationToken = default,
        [Description(GroupDescription)] bool groupByBranch = false,
        [Description(RebaseDescription)] bool rebaseTranslations = false,
        [Description(RebaseOrientationsDescription)] bool rebaseOrientations = false,
        [Description(HolderSnapDescription + " В imageSnaps указаны индексы в выходных OSD. " +
            "Проверьте отклонения xmlCandidate перед использованием holderSelection.assemblyArguments " +
            "для отдельной сборки. При наличии xmlPrecisionErrors поле assemblyArguments равно null. " +
            "В holderSelection.auditInputs указаны хеши и индексы для аудита.")]
        JsonElement? holderSnaps = null,
        [Description("Добавить swissHead с границами поверхностей и зазором проекций в X1 при начальном угле B. " +
            "В surfaceSeparation значение inconclusive не подтверждает контакт. Без поверхности результат null.")]
        bool checkSeparation = false,
        [Description("От 1 до 4 разных углов B от 0 до 90° включительно, отдельно от checkSeparation=true. " +
            "Вернёт swissHeads с границами и зазорами проекций в X1 в порядке запроса для одной пары OSD. " +
            "При явных setup.holderPositionsMm поле holders содержит матрицы гнёзд №7 и №11 в X1 " +
            "по строкам или null при невозможности расчёта. " +
            "Для двух поверхностей без xmlPrecisionErrors сохраните headReference для expectedSwissHead в audit_machine_files. " +
            "Только статические положения. Движение между ними не проверяется.")]
        double[]? swissHeadAnglesDeg = null) => Run(cancellationToken, () =>
            PublishSwissPair(path, manifestSha256, setup, assemblyToX1, bindings, false, null, null, null,
                cancellationToken, groupByBranch, rebaseTranslations, rebaseOrientations, holderSnaps, checkSeparation,
                swissHeadAnglesDeg));

    [McpServerTool(Name = "assemble_swiss_osd_package", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Собрать временный Swiss Type A (X2 - Y) из двух частей головки, с возможностью добавить " +
        "модели шпинделей, основания и линейных осей. Встроенный генератор записывает и проверяет XML. " +
        "Ваши модели сохраняются в локальных системах узлов. " +
        "Поле auditArguments содержит стартовые параметры audit_machine_files при наличии тел. " +
        "Если у X1 и B есть поверхности, передайте headAuditArguments в audit_machine_files для проверки " +
        "при 0°, начальном угле B и 90° без повторов. Таблица expectedAxes передаётся при уникальных axis. " +
        "Только для контрольной сборки с CH при B = 45,25° поле controlChPairArguments даёт запрос " +
        "check_ch_pair для двух статических поз X1 и Y2. Сначала проверьте axisComparison.matches и аудит. " +
        "При наличии controlChPairUnavailable или отсутствии аргументов остановитесь до проверки пары. " +
        "При подтверждённом Home и совпадении полных строк Y1 и X1 поле basePose можно передать в предпросмотр. " +
        "Финальный комплект XML и OSD не проверен в MachineCore, редакторе и CAM.")]
    public static Task<string> AssembleSwissOsdPackage(
        [Description("Локальный путь к *.mm.json из create_osd_package.")] string path,
        [Description("SHA-256 исходных байтов манифеста.")] string manifestSha256,
        [Description("Углы и размеры как в create_swiss_osd_draft.")] JsonElement setup,
        [Description("Поза сборки при равных углах, frame=X1, units=mm, matrixRowMajor.")] JsonElement assemblyToX1,
        [Description("Привязка {nodeId,branch} к fixed или rotating для каждого вхождения.")] JsonElement bindings,
        [Description("Необязательная таблица осей для сравнения с каркасом. Массив объектов с полями role, " +
            "parentRole, axis, connection, directionInBaseAtHome (единичный вектор из трёх чисел), units, " +
            "min, max, limitsEnabled, control. Дополнительно можно проверить home и design в единицах оси, " +
            "scale и inverted. При limitsEnabled=true сервер проверяет Home каркаса по заданным пределам " +
            "даже без home. Строка с role=Y2 включает проверку отдельной ветви Y2. " +
            "Расхождения в axisComparison не меняют сборку.")] JsonElement? expectedAxes = null,
        [Description("Две дополнительные OSD-модели, по одной для C1 и C2. Массив объектов " +
            "{axis,path,sourceSha256,frame,units,allowEmptyAxis?}. Matrix уже в локальной системе оси, " +
            "frame=axis-local, units=mm. Для пустой оси задайте allowEmptyAxis=true.")] JsonElement? spindleImages = null,
        [Description("Дополнительные модели для Base, X2, Y1, Y2, Z1, Z2. От 1 до 6 объектов " +
            "{role,path,sourceSha256,frame,units,allowEmptyAxis?} с разными ролями. " +
            "Matrix в локальной системе узла, frame=node-local, units=mm. Для OSD только с метаданными задайте allowEmptyAxis=true. " +
            "Модель с role=Y2 включает отдельную ветвь в skeleton.kinematicChains.")] JsonElement? nodeImages = null,
        CancellationToken cancellationToken = default,
        [Description(GroupDescription)] bool groupByBranch = false,
        [Description(RebaseDescription)] bool rebaseTranslations = false,
        [Description(RebaseOrientationsDescription)] bool rebaseOrientations = false,
        [Description("Задать пределы в мм для 1–6 разных ролей X1, Y1, Z1, X2, Y2, Z2. " +
            "Массив {role,min,max}. Диапазон включает 0, Home и Design остаются нулевыми. " +
            "Обе границы должны точно сохраняться в Single и XML. Для сравнения отдельно задайте expectedAxes.")]
        JsonElement? linearLimitsMm = null,
        [Description("Создать в Images оболочки CH для всех моделей с поверхностями через встроенный " +
            "генератор CH. Пустые оси сохраняются без CH. Проверяются файлы и матрицы, без симуляции.")]
        bool generateCh = false,
        [Description("Позиция смены инструмента в мм {x1,z1,z2} в пределах ходов. " +
            "Без параметра остаются значения шаблона. Траектория смены не проверяется.")]
        JsonElement? toolChangeMm = null) => Run(cancellationToken, () =>
            PublishSwissPair(path, manifestSha256, setup, assemblyToX1, bindings, true, expectedAxes, spindleImages,
                nodeImages, cancellationToken, groupByBranch, rebaseTranslations, rebaseOrientations,
                linearLimitsMm: linearLimitsMm, generateCh: generateCh, toolChangeMm: toolChangeMm));

    internal static void AddSwissHomePose(JsonObject response, SwissNative.ReadBack data, SwissAxisComparison? spec)
    {
        if (!SwissHomeFrame.Confirmed(data)) return;
        response["skeleton"]!["x1ToBaseAtHome"] = JsonSerializer.SerializeToNode(data.X1ToBaseAtReadback);
        if (spec?.PreviewBasePose(data) is { } pose) response["basePose"] = pose;
    }

    private static async Task<object> PublishSwissPair(string path, string manifestSha256, JsonElement setup,
        JsonElement assemblyToX1, JsonElement bindings, bool assemble, JsonElement? expectedAxes,
        JsonElement? spindleImages, JsonElement? nodeImages, CancellationToken cancellationToken, bool groupByBranch,
        bool rebaseTranslations, bool rebaseOrientations, JsonElement? holderSnaps = null,
        bool checkSeparation = false, double[]? swissHeadAnglesDeg = null, JsonElement? linearLimitsMm = null,
        bool generateCh = false, JsonElement? toolChangeMm = null)
    {
        const string pairError = "SWISS_OSD_PAIR_REQUIRED";
        ValidateSwissHeadAngles(swissHeadAnglesDeg, checkSeparation);
        if ((rebaseTranslations || rebaseOrientations) && !groupByBranch)
            throw new McpException("SWISS_OSD_GROUP_REQUIRED");
        if (rebaseOrientations && !rebaseTranslations)
            throw new McpException("SWISS_OSD_TRANSLATIONS_REQUIRED");
        var spec = expectedAxes is { } rows ? SwissAxisComparison.Parse(rows) : null;
        var limits = linearLimitsMm.HasValue ? SwissLinearLimits.Parse(linearLimitsMm) : null;
        var selection = ReadHolderSnaps(holderSnaps, setup);
        var (_, document, models) = await ReadPackage(path, manifestSha256, "assembly-zero",
            cancellationToken, keepSnapshots: true, selectedSnaps: selection?.Picks);
        var parts = document.Nodes.Where(n => n.Model != null).Select(n =>
            new SwissTools.StepPart(n.Id, n.Model!, models[n.Model!].Info.sha256, [])).ToArray();
        if (parts.Length < 2 || !groupByBranch && parts.Length != 2) throw new McpException(pairError);
        if (parts.Length > 256) throw new McpException("OSD_PACKAGE_ITEM_COUNT");
        var matrices = parts.Select(p => models[p.Model].Info.matrixRowMajor).ToArray();
        var plan = SwissTools.BuildOsdLocalPlan(setup, assemblyToX1, bindings, parts, matrices);
        // GroupBy preserves first occurrence and member order, including repeated source paths.
        var groups = plan.Placements.GroupBy(p => p.ParentId).ToArray();
        if (groups.Length != 2) throw new McpException(pairError);
        var holders = selection is null ? null : ResolveHolderSnaps(setup, selection, plan.Placements.Select(p =>
            new HolderOccurrence(p.NodeId, p.Branch, p.ParentId, models[p.Model], p.OsdToX1!)));
        // The plan also has fallback coordinates. Only report positions supplied by the caller.
        var explicitHolders = swissHeadAnglesDeg != null && setup.TryGetProperty("holderPositionsMm", out _)
            ? plan.Setup.Holders : null;
        var heads = checkSeparation || swissHeadAnglesDeg != null
            ? SwissTools.ImageHeadFrames(setup, plan.Setup, swissHeadAnglesDeg, explicitHolders)
                .Select(frame => new SwissSurfaceProjections(frame)).ToArray()
            : null;
        var copies = new byte[groups.Length][];
        var images = groups.Select((group, index) =>
        {
            var p = group.First();
            var source = models[p.Model];
            var members = group.Select(part => models[part.Model].Snapshot!).ToArray();
            var raw = members[0];
            var snaps = source.Snaps;
            int count = source.Info.snapCount;
            double[][] translations = [[0, 0, 0]];
            double[][] rotations = rebaseOrientations ? [[1, 0, 0, 0, 1, 0, 0, 0, 1]] : [];
            if (members.Length > 1)
            {
                raw = SwissOsdGroup.Combine(members, cancellationToken, rebaseTranslations, rebaseOrientations,
                    out translations, out rotations);
                if (rebaseTranslations)
                    SwissOsdGroup.CheckLocalOffsets(group.Select(part => part.LocalMatrixRowMajor), translations);
                if (rebaseOrientations)
                    SwissOsdGroup.CheckLocalRotations(group.Select(part => part.LocalMatrixRowMajor), rotations);
                var summary = OsdExchange.Read(raw, cancellationToken, out int offset);
                snaps = OsdSnaps.Scan(raw, offset, summary, cancellationToken);
                count = summary.snapCount;
            }
            // Project vertices during the final OSD read, after grouping and applying the file Matrix once.
            var projections = heads?.SelectMany(h => p.ParentId == "AxisX1" ? h.Fixed : h.Rotating).ToArray();
            copies[index] = OsdRigid.SetPose(raw, p.LocalMatrixRowMajor, cancellationToken, projections);
            return new SwissBranchImage(p.Branch, p.ParentId, (assemble ? "Images/" : "") + p.ParentId + ".osd",
                Hash(copies[index]), p.LocalMatrixRowMajor, count, source.Status,
                new { snaps.Points, snaps.Lines, snaps.Arcs, snaps.RawSha256 },
                groupByBranch ? null : p.NodeId, groupByBranch ? null : p.Model, groupByBranch ? null : p.Sha256,
                groupByBranch ? group.Select((part, i) => new SwissImageSource(part.NodeId, part.Model, part.Sha256,
                    models[part.Model].Status, models[part.Model].Info.snapCount,
                    rebaseTranslations ? translations[i] : null,
                    rebaseOrientations ? rotations[i] : null)).ToArray() : null);
        }).ToArray();

        cancellationToken.ThrowIfCancellationRequested();
        SpindleImage[] spindles = spindleImages is { } input ? await ReadSpindleImages(input, cancellationToken) : [];
        SpindleImage[] nodes = nodeImages is { } extra ? await ReadSwissNodeImages(extra, cancellationToken) : [];
        string[] roles = nodes.Select(n => n.Axis).ToArray();
        bool includeSpindles = spindles.Length != 0;
        string[]? chStems = generateCh
            ? images.Where(i => i.Status == "ok").Select(i => i.ParentId)
                .Concat(spindles.Concat(nodes).Where(i => i.Status == "ok").Select(i => SwissImageNodes.Stem(i.Axis)))
                .Order(StringComparer.Ordinal).ToArray()
            : null;
        var frame = assemble
            ? await SwissWorker.CreateSkeleton(setup, includeSpindles, roles, spec?.IncludesY2 == true,
                cancellationToken, linearLimitsMm, chStems, toolChangeMm)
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
                (subfolder ?? output).Write(images[i].ParentId + ".osd", copies[i], images[i].Sha256);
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
                var hulls = chStems == null ? null :
                    await SwissHulls.Generate(subfolder!, chStems, placed, cancellationToken);
                var inventory = await SwissOutput.Verify(output.Path, frame.Id, frame.Guid, frame.ReadBack.EditorVersion,
                    frame.Initial, frame.Design, frame.Center, frame.Thickness, placed, cancellationToken, frame.Holders,
                    includeSpindles, roles, chStems, hulls, builtIn: true);
                if (inventory.Files.Single(f => f.Path == xml).Sha256 != frame.XmlSha256 ||
                    images.Any(image => inventory.Files.Single(f => f.Path == image.Model).Sha256 != image.Sha256) ||
                    spindles.Concat(nodes).Any(s => inventory.Files.Single(f =>
                        f.Path == $"Images/{SwissImageNodes.Stem(s.Axis)}.osd").Sha256 != s.Sha256))
                    throw new McpException("SWISS_ASSEMBLY_MISMATCH");
                cancellationToken.ThrowIfCancellationRequested();
                string xmlPath = Path.Combine(output.Path, xml);
                var auditChains = frame.ReadBack.KinematicChains!;
                // Preserve image pins without a schema location when only the Y2 model was requested.
                if (spec?.IncludesY2 != true && limits?.IncludesY2 != true)
                    auditChains = auditChains with { Y2 = null };
                var auditArguments = SwissAuditArguments.Create(xmlPath, frame.XmlSha256,
                    auditChains, images.Select(i => (i.ParentId, i.Sha256, i.Status))
                        .Concat(spindles.Concat(nodes).Select(i => (i.ParentId, i.Sha256, i.Status))));
                var result = new
                {
                    schema = groupByBranch ? "mm.swiss-osd-assembly/2" : "mm.swiss-osd-assembly/1",
                    template = "Type A (X2 - Y)", units = "mm",
                    manifestSha256, directory = output.Path, temporary = true, frame.Id, frame.Guid,
                    xmlPath, frame.ReadBack.EditorVersion, auditArguments,
                    headAuditArguments = auditArguments?.ForHead(frame.Initial,
                        spec?.HasUniqueAxisNames == true ? expectedAxes : null),
                    images, inventory, document.Diagnostics,
                    skeleton = new
                    {
                        manifestSha256 = SwissOsdDraft.ManifestPin, frame.XmlSha256,
                        source = SwissNative.BuiltIn, xmlReadbackVerified = true, machineCoreVerified = false,
                        frame.ReadBack.KinematicChains, frame.ReadBack.HolderReadback,
                        frame.ReadBack.X1ToBaseAtReadback
                    },
                    source = SwissNative.BuiltIn, xmlReadbackVerified = true,
                    machineCoreVerified = false, editorVerified = false, camVerified = false,
                    motionChecked = false, chChecked = false
                };
                var warnings = toolChangeMm == null && limits != null
                    ? SwissToolChange.Template.OutsideLimits(frame.ReadBack.KinematicChains!) : [];
                if (hulls == null && toolChangeMm == null && warnings.Length == 0 &&
                    comparison == null && !includeSpindles && nodes.Length == 0 &&
                    !SwissHomeFrame.Confirmed(frame.ReadBack)) return result;
                var response = JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web)!.AsObject();
                AddSwissHomePose(response, frame.ReadBack, spec);
                if (toolChangeMm.HasValue) response["toolChangeMm"] = JsonNode.Parse(toolChangeMm.Value.GetRawText());
                if (warnings.Length != 0)
                    response["templateToolChangeOutsideLimits"] = JsonSerializer.SerializeToNode(warnings);
                if (hulls != null)
                    response["generatedCh"] = JsonSerializer.SerializeToNode(hulls, JsonSerializerOptions.Web);
                if (comparison != null)
                    response["axisComparison"] = JsonSerializer.SerializeToNode(comparison, JsonSerializerOptions.Web);
                if (hulls is { Length: 10 } && !groupByBranch && frame.Initial == 45.25)
                    SwissAcceptancePair.AddToResponse(response, xmlPath, inventory, JsonSerializer.SerializeToElement(new
                    {
                        path, manifestSha256, setup, assemblyToX1, bindings, expectedAxes, spindleImages,
                        nodeImages, linearLimitsMm, generateCh, toolChangeMm
                    }));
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
            var imageResult = new
            {
                schema = groupByBranch ? "mm.swiss-osd-images/2" : "mm.swiss-osd-images/1",
                template = "Type A (X2 - Y)", units = "mm",
                manifestSha256, directory = output.Path, temporary = true, images, document.Diagnostics,
                machineCoreVerified = false, camVerified = false, motionChecked = false, chChecked = false
            };
            var precisionErrors = new SwissOsdDraft.XmlParameters(setup).PrecisionErrors(plan.Setup.Holders).ToArray();
            if (holders is null && heads is null && precisionErrors.Length == 0) return imageResult;
            var details = JsonSerializer.SerializeToNode(imageResult, JsonSerializerOptions.Web)!.AsObject();
            if (precisionErrors.Length != 0)
                details["xmlPrecisionErrors"] = JsonSerializer.SerializeToNode(precisionErrors);
            if (heads != null)
            {
                if (swissHeadAnglesDeg is null)
                    details["swissHead"] = Describe(heads[0]);
                else
                {
                    details["swissHeads"] = new JsonArray(heads.Select(Describe).ToArray());
                    if (precisionErrors.Length == 0 && images.All(i => i.Status == "ok"))
                        details["headReference"] = JsonSerializer.SerializeToNode(new SwissHeadReference(setup,
                            images.Single(i => i.ParentId == "AxisX1").Sha256,
                            images.Single(i => i.ParentId == "AxisB").Sha256), SwissTools.Input);
                }
            }

            JsonNode Describe(SwissSurfaceProjections surfaces)
            {
                var pose = surfaces.Frame;
                var fixedToX1 = SwissTools.PlaceHeadImage(pose.First,
                    images.Single(i => i.ParentId == "AxisX1").LocalMatrixRowMajor);
                var rotatingToX1 = SwissTools.PlaceHeadImage(pose.Second,
                    images.Single(i => i.ParentId == "AxisB").LocalMatrixRowMajor);
                var result = JsonSerializer.SerializeToNode(new
                {
                    frame = "X1", units = "mm", angleDeg = pose.Angle, effectiveDeg = pose.Effective,
                    fixedBoundsMm = surfaces.Fixed[0].Limits, rotatingBoundsMm = surfaces.Rotating[0].Limits,
                    surfaceSeparation = surfaces.Measure(fixedToX1, rotatingToX1)
                }, JsonSerializerOptions.Web)!.AsObject();
                if (images.All(i => i.Status == "ok"))
                {
                    result["fixedToX1"] = JsonSerializer.SerializeToNode(fixedToX1);
                    result["rotatingToX1"] = JsonSerializer.SerializeToNode(rotatingToX1);
                }
                if (explicitHolders != null)
                    result["holders"] = JsonSerializer.SerializeToNode(pose.Holders, JsonSerializerOptions.Web);
                return result;
            }
            if (holders is null) return details;
            // Assembly reuses the pinned source package. Only the audit refers to the two generated images.
            var candidate = holders.Rounded is null ? null : JsonSerializer.SerializeToNode(setup)!.AsObject();
            if (candidate != null)
                candidate["holderPositionsMm"] = JsonSerializer.SerializeToNode(holders.Rounded, JsonSerializerOptions.Web);
            details["holderSelection"] = JsonSerializer.SerializeToNode(new
            {
                holderSnaps = selection, holders.Points, holders.Localization, holders.ImageSnaps, setup = candidate,
                assemblyArguments = candidate is null || precisionErrors.Length != 0 ? null : new
                {
                    path, manifestSha256, setup = candidate, assemblyToX1, bindings,
                    groupByBranch, rebaseTranslations, rebaseOrientations
                },
                auditInputs = new
                {
                    expectedImages = images.Select(image => new { image.ParentId, image.Sha256 }),
                    swissHolderSnaps = holders.ImageSnaps
                }
            }, JsonSerializerOptions.Web);
            return details;
        }
        catch
        {
            subfolder?.Cleanup();
            output.Cleanup();
            throw;
        }
    }
}
