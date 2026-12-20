using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public sealed record MachineImagePin(string ParentId, string Sha256, string[]? SchemaPath = null, int? SchemaIndex = null);

public static partial class OsdTools
{
    private sealed record ImageDifference(string ParentId, string Status, string ExpectedSha256, string? ActualSha256);

    private static void ValidateSwissHeadAngles(double[]? angles, bool singlePose)
    {
        if (angles is null) return;
        if (singlePose || angles.Length is < 1 or > 4 || angles.Distinct().Count() != angles.Length)
            throw new McpException("SWISS_HEAD_ANGLES");
        if (angles.Any(angle => angle is not (>= 0 and <= 90)))
            throw new McpException("SWISS_CONTACT_RANGE");
    }

    private static bool ValidParentId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 255 && id.Trim() == id;

    private static bool ValidImagePin(MachineImagePin? pin)
    {
        if (pin is null || !ValidParentId(pin.ParentId) || pin.Sha256 is not { Length: 64 } ||
            !pin.Sha256.All(char.IsAsciiHexDigitLower)) return false;
        if (pin.SchemaPath is not { } path) return pin.SchemaIndex is null;
        return pin.SchemaIndex is not < 0 && path.Length is > 0 and < LinksDepthLimit &&
            path[^1] == pin.ParentId && path.All(ValidParentId);
    }

    private static bool MatchesSchema(MachineImagePin pin, LinkOccurrence link) =>
        pin.SchemaPath is null || link.SchemaPath is { } path &&
            (pin.SchemaIndex == null || pin.SchemaIndex == link.SchemaIndex) &&
            pin.SchemaPath.SequenceEqual(path, StringComparer.Ordinal);

    private static ImageDifference[] CompareImages(MachineImagePin[] expected, ILookup<string?, MachineLink> byParent)
    {
        var differences = new List<ImageDifference>();
        foreach (var pin in expected)
        {
            var matches = byParent[pin.ParentId];
            int count = matches.Count();
            var image = count == 1 ? matches.First().Osd : null;
            // A pinned empty axis can match its file without becoming a required body.
            string? status = count switch
            {
                0 => "missing_link",
                > 1 => "ambiguous_link",
                _ when image?.Status is not ("ok" or "metadata_only" or "no_surface") => "osd_unavailable",
                _ when image.Sha256 != pin.Sha256 => "sha256_mismatch",
                _ when !MatchesSchema(pin, matches.First().Source) => "schema_path_mismatch",
                _ => null
            };
            if (status != null) differences.Add(new(pin.ParentId, status, pin.Sha256, image?.Sha256));
        }
        return differences.ToArray();
    }

    private sealed record MachineLink(LinkOccurrence Source, LinkTarget Osd, LinkTarget Ch, bool? MatchesOsdSibling)
    {
        // Unassigned links and empty axes are permitted outside the caller's required set.
        internal bool ReferencesValid => Ch.Status == "ok" ? Osd.Status == "ok" :
            Ch.Status == "unassigned" && Osd.Status is "ok" or "unassigned" or "metadata_only" or "no_surface";
    }

    [McpServerTool(Name = "audit_machine_files", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Проверить файлы модели по локальному XML. Читает все ImageFile и их CHFileName. " +
        "Для каждого обязательного узла нужны одна ссылка, поверхность OSD и оболочки CH v1. " +
        "Проверьте links[].ch.matchesOsdSibling. При false путь в XML отличается от соседнего CH с именем OSD. " +
        "Для отрисовки проверьте links[].osd.shadeWire. missing означает отсутствие маркеров проходов, nonstandard — отклонение от двух проходов. " +
        "complete относится к файлам по ссылкам XML. Для контрольного Swiss с CH нужны complete=true, " +
        "imageComparison.matches=true для 10 моделей и xmlAxisComparison.matches=true для 9 осей. " +
        "collisionPairs показывает исключения и ссылки в явном XML. Без проверки соответствия формы, кинематики и столкновений.")]
    public static Task<string> AuditMachineFiles(
        [Description("Полный локальный путь к XML станка.")] string path,
        [Description("SHA-256 XML, 64 строчные шестнадцатеричные цифры.")] string sourceSha256,
        [Description("От 1 до 512 разных ID прямых родителей ImageFile. При отсутствии ID укажите имя элемента, например AxisX1 и AxisB. " +
            "Пустые оси сохраняйте в expectedImages без включения в requiredBodies.")]
        string[] requiredBodies,
        [Description("Для Swiss Type A можно указать угол ручной B от 0 до 90°. " +
            "Вернёт в swissHead позы, габариты и привязки каждой поверхности в X1. " +
            "holders содержит матрицы гнёзд №7 и №11 в X1 или null для неподдержанной пары. " +
            "xmlAxisParameters показывает явные Min, Max и InitialValue из XML для девяти осей шаблона. " +
            "explicitlyDisabled=true отмечает явное отключение линейной оси в XML даже при совпадении чисел. " +
            "surfaceSeparation показывает зазор проекций AxisX1 и AxisB, если он найден. Без расчёта столкновений.")]
        double? swissHeadDeg = null, CancellationToken cancellationToken = default,
        [Description("Необязательно, от 1 до 512 пар parentId и sha256 из сохранённой сборки. " +
            "Укажите SHA-256 итогового OSD в нижнем регистре. Можно добавить schemaPath от Schema до родителя " +
            "и schemaIndex с нуля. При расхождениях смотрите imageComparison.differences.")]
        MachineImagePin[]? expectedImages = null,
        [Description("С swissHeadDeg, swissHeadAnglesDeg или swissAxesOnly=true. Спецификация expectedAxes из assemble_swiss_osd_package. " +
            "В xmlAxisComparison сравниваются по axis числа min, max и заданный home с XML. " +
            "При limitsEnabled=true проверяется также попадание InitialValue в диапазон спецификации. " +
            "Без проверки единиц и кинематики. Результат не влияет на complete.")]
        JsonElement? expectedAxes = null,
        [Description("От 1 до 4 разных углов ручной B от 0 до 90° включительно. Указывайте отдельно от swissHeadDeg. " +
            "Вернёт swissHeads в порядке запроса по одним и тем же файлам. Только статические положения. " +
            "Для контрольной пары проверьте 0°, 45,25° и 90°, initialDeg=45.25, designDeg=0, " +
            "effectiveDeg=angleDeg и отсутствие explicitlyDisabled=true. Проектный угол сверяйте отдельно от xmlAxisComparison.")]
        double[]? swissHeadAnglesDeg = null,
        [Description("С swissHeadDeg или swissHeadAnglesDeg. Сколько первых привязок Snap показать на каждой " +
            "половине головки при каждом угле. От 1 до 32, по умолчанию 8.")]
        int? swissSnapLimit = null,
        [Description("Для Swiss Type A передайте holderSelection.imageSnaps из create_swiss_osd_images. " +
            "Нужны угол или углы B и expectedImages для AxisX1 и AxisB. В holderComparison для каждого " +
            "угла возвращаются начало гнезда минус точка OSD в X1 и расстояние в мм, без допуска.")]
        JsonElement? swissHolderSnaps = null,
        [Description("Прочитать xmlAxisParameters из SwissLathe2ChannelTemplate без расчёта головки, даже при отключённой B. " +
            "Не задавайте углы B или параметры Snap. Статус limits_only означает явные Min и Max без InitialValue. " +
            "Обычная проверка файлов выполняется. Унаследованные значения не подставляются.")]
        bool swissAxesOnly = false,
        [Description("С углом или углами B передайте headReference из create_swiss_osd_images до сборки. " +
            "headComparison сверит обе поверхности по SHA-256, начальный и проектный углы, центр B, толщину и гнёзда №7 и №11. " +
            "При пропуске holderPositionsMm ожидаются шаблонные [1,2,3]. На complete результат не влияет.")]
        JsonElement? expectedSwissHead = null) => Run(cancellationToken, async () =>
    {
        if (requiredBodies is not { Length: > 0 and <= LinksCountLimit } ||
            requiredBodies.Any(id => !ValidParentId(id)) ||
            requiredBodies.Distinct(StringComparer.Ordinal).Count() != requiredBodies.Length)
            throw new McpException("MACHINE_REQUIRED_BODIES");
        if (expectedImages != null &&
            (expectedImages.Length is 0 or > LinksCountLimit ||
             expectedImages.Any(pin => !ValidImagePin(pin)) ||
             expectedImages.Select(pin => pin.ParentId).Distinct(StringComparer.Ordinal).Count() != expectedImages.Length))
            throw new McpException("MACHINE_EXPECTED_IMAGES");
        ValidateSwissHeadAngles(swissHeadAnglesDeg, swissHeadDeg != null);
        if (swissSnapLimit is < 1 or > 32) throw new McpException("SWISS_SNAP_LIMIT");
        if (swissAxesOnly && (swissHeadDeg != null || swissHeadAnglesDeg != null ||
            swissSnapLimit != null || swissHolderSnaps != null || expectedSwissHead != null))
            throw new McpException("SWISS_AXES_MODE_CONFLICT");
        if ((expectedAxes != null && !swissAxesOnly || swissSnapLimit != null || swissHolderSnaps != null ||
             expectedSwissHead != null) &&
            swissHeadDeg == null && swissHeadAnglesDeg == null)
            throw new McpException("SWISS_HEAD_ANGLE_REQUIRED");
        var reference = expectedSwissHead is { } preview ? SwissHeadReference.Read(preview) : null;
        var picks = swissHolderSnaps is { } input ? ReadImageSnaps(input, expectedImages) : null;
        var axisSpec = expectedAxes is { } rows ? SwissAxisComparison.ParseXmlExpectations(rows) : null;

        byte[] xml = await Snapshot(path, sourceSha256, cancellationToken, ".xml", limit: LinksXmlLimit);
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var occurrences = ParseLinks(xml, cancellationToken, includeSchemaPaths: true);
        var standaloneAxes = swissAxesOnly
            ? ReadSwissAxisParameters(ReadSwissMachine(xml, "SWISS_AXES_LAYOUT"), standalone: true)
            : null;
        ContactSetup? setup = null;
        SwissSurfaceProjections[] heads = [];
        ILookup<string, OsdExchange.SurfaceBounds>? projections = null;
        ILookup<string, int>? selectedPoints = null;
        if (swissHeadDeg != null || swissHeadAnglesDeg != null)
        {
            if (swissHeadDeg is double angle && angle is not (>= 0 and <= 90))
                throw new McpException("SWISS_CONTACT_RANGE");
            if (occurrences.Count(l => l.ParentId == "AxisX1") != 1 ||
                occurrences.Count(l => l.ParentId == "AxisB") != 1)
                throw new McpException("SWISS_CONTACT_LAYOUT");
            setup = ContactSettings(xml, readAudit: true);
            double[] angles = swissHeadAnglesDeg ?? [swissHeadDeg!.Value];
            heads = angles.Select(a => new SwissSurfaceProjections(SwissTools.HeadFrame(setup, a))).ToArray();
            // Register all poses before the first read, even when both branches share another node's file.
            var headLinks = occurrences.Where(l => l.ParentId is "AxisX1" or "AxisB").ToArray();
            if (picks != null)
                selectedPoints = headLinks.ToLookup(l => RelativeModel(l.Reference ?? "", ".osd") ?? "",
                    l => (l.ParentId == "AxisX1" ? picks.Lathe7 : picks.Axial11).Index, StringComparer.OrdinalIgnoreCase);
            projections = headLinks
                .SelectMany(l => heads.SelectMany(h => l.ParentId == "AxisX1" ? h.Fixed : h.Rotating),
                    (l, bounds) => (l.Reference, bounds))
                .ToLookup(p => RelativeModel(p.Reference ?? "", ".osd") ?? "",
                    p => p.bounds, StringComparer.OrdinalIgnoreCase);
        }
        var reader = new LinkReader(folder, cancellationToken, audit: true, projections,
            swissSnapLimit ?? OsdSnaps.DefaultPreviewLimit, selectedPoints);
        var links = new List<MachineLink>(occurrences.Count);
        foreach (var occurrence in occurrences)
        {
            if (occurrence.ParentId is { Length: > 255 }) throw new McpException("MACHINE_PARENT_ID_LIMIT");
            var (osdPath, osd) = await reader.Resolve(occurrence.Reference, ".osd");
            var (chPath, ch) = await reader.Resolve(occurrence.ChReference, ".ch");
            // A fast transition planner may use the OSD's sibling even when the XML names a different CH.
            // Compare only the normalized references. Never probe an undeclared file.
            bool? matches = osdPath == null || chPath == null ? null :
                string.Equals(Path.ChangeExtension(osdPath, ".ch"), chPath, StringComparison.OrdinalIgnoreCase);
            links.Add(new(occurrence, osd, ch, matches));
        }

        var byParent = links.ToLookup(link => link.Source.ParentId, StringComparer.Ordinal);
        var bodies = requiredBodies.Select(id =>
        {
            var matches = byParent[id];
            int count = matches.Count();
            string status = count switch
            {
                0 => "missing_link",
                > 1 => "ambiguous_link",
                _ when matches.First().Osd.Status != "ok" => "osd_required",
                _ when matches.First().Ch.Status != "ok" => "ch_required",
                _ => "ok"
            };
            return new { id, status, linkCount = count };
        }).ToArray();

        var differences = expectedImages == null ? null : CompareImages(expectedImages, byParent);
        if (picks != null && differences!.Any(d => d.ParentId is "AxisX1" or "AxisB"))
            throw new McpException("SWISS_HOLDER_IMAGES");
        var audit = new
        {
            schema = "mm.machine-files/1", sourceSha256, reader.UniqueBytes, linkCount = links.Count,
            complete = differences is not { Length: > 0 } &&
                bodies.All(body => body.status == "ok") && links.All(link => link.ReferencesValid),
            requiredBodies = bodies,
            links = links.Select(link => new
            {
                link.Source.ParentId, link.Source.SchemaPath, link.Source.SchemaIndex, link.ReferencesValid,
                osd = new
                {
                    link.Source.Reference, link.Osd.Status, link.Osd.Sha256, link.Osd.ByteCount,
                    link.Osd.SurfaceTriangles, link.Osd.ShadeWire
                },
                ch = new
                {
                    reference = link.Source.ChReference, link.Ch.Status, link.Ch.Sha256, link.Ch.ByteCount,
                    link.Ch.HullData, link.MatchesOsdSibling
                }
            }).ToArray(),
            schemeContentHash = SchemeDigest.Inspect(xml),
            collisionPairs = KinematicCollisions.Inspect(LoadDraftXml(xml)),
            branchActivityChecked = false, shapeMatchChecked = false, motionChecked = false, collisionsChecked = false
        };
        if (setup is null && expectedImages is null && standaloneAxes is null) return audit;
        var response = JsonSerializer.SerializeToNode(audit, JsonSerializerOptions.Web)!.AsObject();
        if (expectedImages != null && differences != null)
            response["imageComparison"] = JsonSerializer.SerializeToNode(new
            {
                matches = differences.Length == 0, expectedCount = expectedImages.Length,
                matchedCount = expectedImages.Length - differences.Length, differences
            }, JsonSerializerOptions.Web);
        if (standaloneAxes != null)
            response["xmlAxisParameters"] = JsonSerializer.SerializeToNode(standaloneAxes, JsonSerializerOptions.Web);
        if (axisSpec != null)
            response["xmlAxisComparison"] = JsonSerializer.SerializeToNode(
                axisSpec.CompareXmlParameters(standaloneAxes ?? setup!.XmlAxisParameters!), JsonSerializerOptions.Web);
        if (setup is null) return response;

        // Use the matrices from the exact OSD snapshots reported above. A missing surface has no pose.
        var fixedImage = byParent["AxisX1"].Single().Osd;
        var movingImage = byParent["AxisB"].Single().Osd;
        if (reference != null)
            response["headComparison"] = CompareSwissHead(reference, setup, fixedImage, movingImage);
        if (swissHeadAnglesDeg is null)
            response["swissHead"] = AuditHeadPose(setup, heads[0], fixedImage, movingImage, picks);
        else
            response["swissHeads"] = new JsonArray(
                heads.Select(h => AuditHeadPose(setup, h, fixedImage, movingImage, picks)).ToArray());
        return response;
    });

    private static JsonObject AuditHeadPose(ContactSetup setup, SwissSurfaceProjections surfaces,
        LinkTarget fixedImage, LinkTarget movingImage, HolderImageSnaps? picks)
    {
        var frame = surfaces.Frame;
        var fixedToX1 = SwissTools.PlaceHeadImage(frame.First, fixedImage.Status == "ok" ? fixedImage.LocalMatrix : null);
        var rotatingToX1 = SwissTools.PlaceHeadImage(frame.Second, movingImage.Status == "ok" ? movingImage.LocalMatrix : null);
        static OsdSnaps.Preview? Preview(LinkTarget image, double[]? pose) =>
            pose is null ? null : OsdSnaps.PlacePreview(image.SnapSamples!, image.SnapCount, pose);

        var pose = new
        {
            frame = "X1", units = "mm", setup.InitialDeg, setup.DesignDeg, setup.CenterInX1Mm,
            angleDeg = frame.Angle, effectiveDeg = frame.Effective, frame.Holders, setup.XmlAxisParameters,
            fixedToX1, rotatingToX1,
            fixedBoundsMm = fixedToX1 is null ? null : surfaces.Fixed[0].Limits,
            rotatingBoundsMm = rotatingToX1 is null ? null : surfaces.Rotating[0].Limits,
            surfaceSeparation = surfaces.Measure(fixedToX1, rotatingToX1),
            fixedSnaps = Preview(fixedImage, fixedToX1), rotatingSnaps = Preview(movingImage, rotatingToX1)
        };
        var result = JsonSerializer.SerializeToNode(pose, JsonSerializerOptions.Web)!.AsObject();
        if (picks is null) return result;
        if (frame.Holders is not { } holders) throw new McpException("SWISS_HOLDER_LAYOUT");
        var comparison = new
        {
            lathe7 = CompareHolderPoint(picks.Lathe7, fixedImage, pose.fixedSnaps, fixedToX1, holders.Lathe7),
            axial11 = CompareHolderPoint(picks.Axial11, movingImage, pose.rotatingSnaps, rotatingToX1, holders.Axial11)
        };
        result["holderComparison"] = JsonSerializer.SerializeToNode(comparison, JsonSerializerOptions.Web);
        return result;
    }
}
