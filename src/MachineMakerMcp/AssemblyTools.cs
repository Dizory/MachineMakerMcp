using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class AssemblyTools
{
    internal sealed record Manifest(string Schema, string Units, Node[] Nodes, Asset[] Models, Diagnostic[] Diagnostics);
    internal sealed record Node(string Id, string? Parent, string? Name, string? Model);
    internal sealed record Asset(string Path, string? Sha256, string Ch,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StepAppearance? Appearance = null);
    internal sealed record Diagnostic(string Code, int? Line);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    private static async Task<Manifest> ReadManifest(string path, CancellationToken cancellationToken,
        JsonElement layout = default)
    {
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".mm.json", StringComparison.OrdinalIgnoreCase)
            || Path.GetFullPath(path).StartsWith(@"\\", StringComparison.Ordinal))
            throw new McpException("ASSEMBLY_PATH");
        await using var file = File.OpenRead(path);
        long length = file.Length;
        if (length is < 2 or > StepWorker.ManifestLimit) throw new McpException("ASSEMBLY_SIZE");
        var bytes = new byte[(int)length];
        await file.ReadExactlyAsync(bytes, cancellationToken);
        var document = ParseManifest(bytes);
        cancellationToken.ThrowIfCancellationRequested();
        CheckManifestPin(layout, bytes);
        return document;
    }

    internal sealed record StepManifest(int Nodes, int Diagnostics, Dictionary<string, string> Images,
        (string NodeId, string Model)[] Occurrences)
    {
        internal Dictionary<string, StepAppearance?> Appearance { get; init; } = [];
    }

    internal static StepManifest CheckStepManifest(byte[] bytes, bool confirmed = false)
    {
        var doc = ParseManifest(bytes);
        if (doc.Units != (confirmed ? "mm" : "unknown") || doc.Models.Any(m => m.Sha256 == null || m.Ch != "not_requested"
                || !Regex.IsMatch(m.Path, @"\A[0-9a-f]{32}\.OSD\z")))
            throw new McpException("STEP_OUTPUT_INVALID");
        return new StepManifest(doc.Nodes.Length, doc.Diagnostics.Length,
            doc.Models.ToDictionary(m => m.Path, m => m.Sha256!, StringComparer.Ordinal),
            doc.Nodes.Where(n => n.Model != null).Select(n => (n.Id, n.Model!)).ToArray())
            { Appearance = doc.Models.ToDictionary(m => m.Path, m => m.Appearance, StringComparer.Ordinal) };
    }

    internal static void ValidateGeneratedManifest(byte[] bytes) => _ = ParseManifest(bytes);

    internal static Manifest ParsePinnedManifest(byte[] bytes, string manifestSha256)
    {
        VerifyManifestDigest(bytes, manifestSha256);
        return ParseManifest(bytes);
    }

    private static Manifest ParseManifest(byte[] bytes)
    {
        Manifest document;
        try
        {
            // Skip a UTF-8 BOM only for parsing. The digest covers this exact snapshot, including the BOM.
            int offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            document = JsonSerializer.Deserialize<Manifest>(bytes.AsSpan(offset), Json)
                ?? throw new JsonException();
        }
        catch (JsonException) { throw new McpException("ASSEMBLY_FORMAT"); }
        Validate(document);
        return document;
    }

    internal const string PinDescription = " Необязательный layout.manifestSha256 — SHA-256 исходных байтов манифеста, 64 строчные шестнадцатеричные цифры.";

    private static void CheckManifestPin(JsonElement layout, byte[] bytes)
    {
        if (layout.ValueKind != JsonValueKind.Object || !layout.TryGetProperty("manifestSha256", out var pin))
            return;
        if (layout.EnumerateObject().Count(p => p.NameEquals("manifestSha256")) != 1 ||
            pin.ValueKind != JsonValueKind.String)
            throw new McpException("LAYOUT_FORMAT");
        VerifyManifestDigest(bytes, pin.GetString());
    }

    private static void VerifyManifestDigest(byte[] bytes, string? expected)
    {
        if (expected is not { Length: 64 } || !expected.All(char.IsAsciiHexDigitLower))
            throw new McpException("LAYOUT_FORMAT");
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != expected)
            throw new McpException("LAYOUT_MANIFEST_MISMATCH");
    }

    private sealed record LayoutNode(string Id, string? Parent);
    private sealed record Binding(string NodeId, string Target);
    private sealed record Layout(LayoutNode[] Nodes, Binding[] Bindings, JsonElement ManifestSha256 = default);
    internal sealed record Assignment(string NodeId, string Model, string Target);
    private sealed record ModelResult(string Path, string Ch, string Status, JsonElement? Mesh);

    [McpServerTool(Name = "preview_machine_layout", ReadOnly = true),
     Description("Проверить дерево Base, X, Y, Z и привязки вхождений mm.assembly/1. Читает только манифест. Не проверяет OSD, движения или готовность станка.")]
    public static async Task<string> PreviewMachineLayout(
        [Description("Полный локальный путь к файлу *.mm.json")] string path,
        [Description("Объект с nodes [{id,parent}] и bindings [{nodeId,target}]. Корень Base с parent=null. Для каждого узла сборки с моделью нужна одна привязка." + PinDescription)] JsonElement layout,
        CancellationToken cancellationToken)
    {
        var document = await ReadManifest(path, cancellationToken, layout);
        var (nodes, assignments) = BindLayout(document, layout);
        return JsonSerializer.Serialize(new
        {
            schema = "mm.layout-preview/1", document.Units, nodes, assignments,
            document.Diagnostics, geometryChecked = false
        }, Json);
    }

    private static (LayoutNode[] Nodes, Assignment[] Assignments) BindLayout(Manifest document, JsonElement layout)
    {
        Layout plan;
        try { plan = layout.Deserialize<Layout>(Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException("LAYOUT_FORMAT"); }

        var parents = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (plan.Nodes.Length != 4) throw new McpException("LAYOUT_TREE");
        foreach (var n in plan.Nodes)
            if (n is null || n.Id is not ("Base" or "X" or "Y" or "Z") || !parents.TryAdd(n.Id, n.Parent))
                throw new McpException("LAYOUT_TREE");
        if (parents["Base"] is not null) throw new McpException("LAYOUT_TREE");
        foreach (var id in parents.Keys)
        {
            var current = id;
            for (int depth = 0; current != "Base"; depth++)
            {
                if (depth >= parents.Count - 1 || !parents.TryGetValue(current, out var next) || next is null)
                    throw new McpException("LAYOUT_TREE");
                current = next;
            }
        }

        var occurrences = document.Nodes.Where(n => n.Model is not null).ToArray();
        var ids = occurrences.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var b in plan.Bindings)
        {
            if (b is null) throw new McpException("LAYOUT_FORMAT");
            if (!ids.Contains(b.NodeId)) throw new McpException("LAYOUT_SOURCE");
            if (!parents.ContainsKey(b.Target)) throw new McpException("LAYOUT_TARGET");
            if (!targets.TryAdd(b.NodeId, b.Target)) throw new McpException("LAYOUT_DUPLICATE");
        }
        if (occurrences.Length == 0 || targets.Count != occurrences.Length)
            throw new McpException("LAYOUT_INCOMPLETE");

        return (plan.Nodes, occurrences.Select(n => new Assignment(n.Id, n.Model!, targets[n.Id])).ToArray());
    }

    internal sealed record Placement(string NodeId, double[] MatrixRowMajor);
    private sealed record PosePlan(string Units, Placement[] Placements);
    private sealed record FramedPosePlan(string Frame, string Units, Placement[] Placements);

    [McpServerTool(Name = "preview_machine_placements", ReadOnly = true),
     Description("Проверить привязки и заданные локальные позы вхождений в миллиметрах. Читает только манифест. Не проверяет OSD и кинематику.")]
    public static async Task<string> PreviewMachinePlacements(
        [Description("Полный локальный путь к *.mm.json с units=mm")] string path,
        [Description("Объект с nodes и bindings как в preview_machine_layout." + PinDescription)] JsonElement layout,
        [Description("Объект с units=mm и placements [{nodeId,matrixRowMajor}]. На каждое вхождение одна итоговая матрица из сетки в систему узла. 16 чисел по строкам, перенос в последнем столбце.")] JsonElement poses,
        CancellationToken cancellationToken)
    {
        var document = await ReadManifest(path, cancellationToken, layout);
        var (nodes, assignments) = BindLayout(document, layout);
        var matrices = BindPoses(document, assignments, poses);
        return JsonSerializer.Serialize(new
        {
            schema = "mm.placement-preview/1", document.Units, nodes,
            assignments = assignments.Select(a => new
            {
                a.NodeId, a.Model, a.Target, matrixRowMajor = matrices[a.NodeId]
            }),
            document.Diagnostics, geometryChecked = false, kinematicsChecked = false
        }, Json);
    }

    private static Dictionary<string, double[]> BindPoses(Manifest document, Assignment[] assignments, JsonElement poses)
    {
        PosePlan plan;
        try { plan = poses.Deserialize<PosePlan>(Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException("POSE_FORMAT"); }
        return ValidatePoses(document.Units, assignments, plan);
    }

    private static Dictionary<string, double[]> BindFramedPoses(string units, Assignment[] assignments,
        JsonElement poses, string frame)
    {
        if (poses.ValueKind != JsonValueKind.Object) throw new McpException("POSE_FORMAT");
        FramedPosePlan plan;
        try { plan = poses.Deserialize<FramedPosePlan>(Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException("POSE_FORMAT"); }
        if (plan.Frame != frame) throw new McpException("POSE_FRAME");
        return ValidatePoses(units, assignments, new PosePlan(plan.Units, plan.Placements));
    }

    private static Dictionary<string, double[]> ValidatePoses(string units, Assignment[] assignments, PosePlan plan)
    {
        if (units != "mm" || plan.Units != "mm") throw new McpException("POSE_UNITS");
        var ids = assignments.Select(a => a.NodeId).ToHashSet(StringComparer.Ordinal);
        var matrices = new Dictionary<string, double[]>(StringComparer.Ordinal);
        foreach (var item in plan.Placements)
        {
            if (item is null) throw new McpException("POSE_FORMAT");
            if (!ids.Contains(item.NodeId)) throw new McpException("POSE_SOURCE");
            if (!matrices.TryAdd(item.NodeId, item.MatrixRowMajor)) throw new McpException("POSE_DUPLICATE");
            if (!IsRigid(item.MatrixRowMajor)) throw new McpException("POSE_MATRIX");
        }
        if (matrices.Count != ids.Count) throw new McpException("POSE_INCOMPLETE");
        return matrices;
    }

    private sealed record ReferencePoints(string Frame, string Units, double[] SpindleFace, double[] TableCenter);
    internal sealed record ReferencePlan(double[] AxisY, Placement[] Placements);

    private const string AssemblyFrame = "assembly-zero";

    private static double Difference(double value, double origin)
    {
        double result = value - origin;
        return double.IsFinite(result) ? result : throw new McpException("REFERENCE_FORMAT");
    }

    private static (ReferencePoints Points, double[] AxisY) ParseReference(JsonElement referencePoints)
    {
        if (referencePoints.ValueKind != JsonValueKind.Object) throw new McpException("REFERENCE_FORMAT");
        ReferencePoints points;
        try { points = referencePoints.Deserialize<ReferencePoints>(Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException("REFERENCE_FORMAT"); }
        if (points.Frame != AssemblyFrame || points.Units != "mm" ||
            points.SpindleFace.Length != 3 || points.TableCenter.Length != 3 ||
            !points.SpindleFace.All(double.IsFinite) || !points.TableCenter.All(double.IsFinite))
            throw new McpException("REFERENCE_FORMAT");

        return (points, points.TableCenter.Zip(points.SpindleFace, Difference).ToArray());
    }

    [McpServerTool(Name = "check_milling_reference", ReadOnly = true),
     Description("Сверить локальный перенос AxisY после сохранения фрезерной схемы Z/YX с исходными точками. " +
        "Читает только XML. Проверка не охватывает геометрию, целостность схемы и движения.")]
    public static async Task<string> CheckMillingReference(
        [Description("Полный локальный путь к XML схемы, до 4 МиБ.")] string path,
        [Description(PointsDescription)] JsonElement referencePoints,
        CancellationToken cancellationToken)
    {
        var expected = ParseReference(referencePoints).AxisY;
        var bytes = await ReferenceCheck.Read(path, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return JsonSerializer.Serialize(ReferenceCheck.Compare(bytes, expected), Json);
    }

    // Z/YX at zero, with aligned assembly and Base directions. Only AxisY has a static offset.
    // Assignments must already be bound to the template, including any Fixed occurrences.
    internal static ReferencePlan LocalizeAssembly(string units, Assignment[] assignments, JsonElement referencePoints,
        JsonElement assemblyPoses, IReadOnlyDictionary<string, double[]>? explicitLocal = null)
    {
        var (points, axisY) = ParseReference(referencePoints);
        var source = BindFramedPoses(units, assignments, assemblyPoses, AssemblyFrame);
        if (explicitLocal != null && explicitLocal.Count != assignments.Length)
            throw new McpException("REFERENCE_CONFLICT");
        var placements = new Placement[assignments.Length];
        for (int i = 0; i < assignments.Length; i++)
        {
            var a = assignments[i];
            var origin = a.Target switch
            {
                "X" or "Y" => points.TableCenter,
                "Base" or "Z" => points.SpindleFace,
                _ => throw new McpException("TEMPLATE_TREE")
            };
            double[] local = [.. source[a.NodeId]];
            for (int row = 0; row < 3; row++)
            {
                int index = row * 4 + 3;
                local[index] = Difference(local[index], origin[row]);
            }
            if (explicitLocal != null && (!explicitLocal.TryGetValue(a.NodeId, out var given) ||
                !local.AsSpan().SequenceEqual(given)))
                throw new McpException("REFERENCE_CONFLICT");
            placements[i] = new Placement(a.NodeId, local);
        }
        return new ReferencePlan(axisY, placements);
    }

    private static bool IsMillingTree(LayoutNode[] nodes) =>
        nodes.All(n => n.Parent == (n.Id switch { "Base" => null, "X" => "Y", _ => "Base" }));

    internal const string FixedDescription =
        "Список nodeId для отдельных неподвижных деталей под повторной целью X, Y или Z. На самой оси допускается до одного прямого назначения. Для непустого списка до 64 изображений суммарно.";

    private static Dictionary<string, string> FixedImages(Assignment[] assignments, string[]? fixedNodeIds)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (fixedNodeIds is not { Length: > 0 }) return result;
        if (assignments.Length > MillingImage.MaxImages) throw new McpException("IMAGE_COUNT");
        var targets = assignments.ToDictionary(a => a.NodeId, a => a.Target, StringComparer.Ordinal);
        var counts = assignments.CountBy(a => a.Target).ToDictionary();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in fixedNodeIds)
        {
            if (id is null || !targets.TryGetValue(id, out var axis) || result.ContainsKey(id))
                throw new McpException("FIXED_NODE");
            if (axis == "Base" || counts[axis] < 2) throw new McpException("FIXED_TARGET");
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(id));
            string name = axis + "Part" + Convert.ToHexString(digest.AsSpan(0, 8));
            if (!names.Add(name)) throw new McpException("FIXED_ID_COLLISION");
            result.Add(id, name);
        }
        return result;
    }

    private static bool HasRepeatedTarget(Assignment[] assignments, Dictionary<string, string> children) =>
        assignments.Where(a => !children.ContainsKey(a.NodeId)).DistinctBy(a => a.Target).Count()
            != assignments.Length - children.Count;

    private static Dictionary<string, string> RequireMillingLayout(LayoutNode[] nodes, Assignment[] assignments,
        string[]? fixedNodeIds)
    {
        if (!IsMillingTree(nodes)) throw new McpException("TEMPLATE_TREE");
        var children = FixedImages(assignments, fixedNodeIds);
        if (HasRepeatedTarget(assignments, children)) throw new McpException("TARGET_REUSED");
        return children;
    }

    // A nullable tool parameter alone cannot distinguish an omitted field from explicit JSON null.
    internal static JsonElement Argument(string key, JsonElement? value, RequestContext<CallToolRequestParams>? context) =>
        context?.Params?.Arguments?.TryGetValue(key, out var raw) == true ? raw : value.GetValueOrDefault();

    internal const string PointsDescription =
        "Объект {frame: assembly-zero, units: mm, spindleFace: [x,y,z], tableCenter: [x,y,z]}. " +
        "Торец главного шпинделя на оси и центр рабочей поверхности стола при нулевых осях в общей СК сборки.";
    internal const string AssemblyDescription =
        "Объект с frame=assembly-zero, units=mm и placements [{nodeId,matrixRowMajor}]. " +
        "Из сетки в исходную сборку, 16 чисел по строкам. Направления осей сборки и Base должны совпадать.";

    private static object ReferenceFrames(ReferencePlan plan) => new
    {
        units = "mm", axisY = plan.AxisY, toolBase = new double[3], workpieceBase = plan.AxisY
    };

    [McpServerTool(Name = "localize_assembly_poses", ReadOnly = true),
     Description("Рассчитать локальные позы для фрезерной схемы Z/YX с началом Base на торце шпинделя. " +
        "Читает только манифест. Для проверки передайте poses вместе с referencePoints и assemblyPoses в check_milling_export. " +
        "Эти позы несовместимы со стандартной схемой со сдвигом Z на 400 мм.")]
    public static async Task<string> LocalizeAssemblyPoses(
        [Description("Полный локальный путь к *.mm.json с units=mm")] string path,
        [Description("Дерево Base → Y → X и Base → Z с bindings." + PinDescription)] JsonElement layout,
        [Description(PointsDescription)] JsonElement referencePoints,
        [Description(AssemblyDescription)] JsonElement assemblyPoses,
        CancellationToken cancellationToken,
        [Description(FixedDescription)] string[]? fixedNodeIds = null,
        [Description("Необязательные локальные poses для точной сверки по nodeId без повторного сдвига.")] JsonElement? poses = null,
        RequestContext<CallToolRequestParams>? context = null)
    {
        var document = await ReadManifest(path, cancellationToken, layout);
        var (nodes, assignments) = BindLayout(document, layout);
        RequireMillingLayout(nodes, assignments, fixedNodeIds);
        var local = Argument(nameof(poses), poses, context);
        var given = local.ValueKind == JsonValueKind.Undefined ? null : BindPoses(document, assignments, local);
        var plan = LocalizeAssembly(document.Units, assignments, referencePoints, assemblyPoses, given);
        return JsonSerializer.Serialize(new
        {
            schema = "mm.assembly-local-poses/1", template = MillingResources.Template,
            reference = ReferenceFrames(plan), poses = new PosePlan(document.Units, plan.Placements),
            document.Diagnostics, geometryChecked = false, kinematicsChecked = false
        }, Json);
    }

    [McpServerTool(Name = "localize_milling_poses", ReadOnly = true),
     Description("Пересчитать заданные в Base статические позы сеток в локальные poses для MillMachine_3d_Z_Tool_YX_Workpiece. Читает только манифест. Не определяет позы CAD, положение движущихся осей или систему координат детали.")]
    public static async Task<string> LocalizeMillingPoses(
        [Description("Полный локальный путь к *.mm.json с units=mm")] string path,
        [Description("Дерево Base → Y → X и Base → Z с bindings." + PinDescription)] JsonElement layout,
        [Description("Объект с frame=Base, units=mm, placements [{nodeId,matrixRowMajor}]. Матрица из сетки в Base, 16 чисел по строкам. Используйте только для исходных поз в Base.")] JsonElement basePoses,
        CancellationToken cancellationToken,
        [Description(FixedDescription)] string[]? fixedNodeIds = null)
    {
        var document = await ReadManifest(path, cancellationToken, layout);
        var (nodes, assignments) = BindLayout(document, layout);
        RequireMillingLayout(nodes, assignments, fixedNodeIds);
        var matrices = BindFramedPoses(document.Units, assignments, basePoses, "Base");
        var placements = assignments.Select(a =>
        {
            double[] local = [.. matrices[a.NodeId]];
            // Left multiplication by inverse(Tz) affects only row 3, column 4.
            if (a.Target == "Z") local[11] -= MillingResources.AxisZOffsetMm;
            return new Placement(a.NodeId, local);
        }).ToArray();
        return JsonSerializer.Serialize(new
        {
            schema = "mm.milling-local-poses/1", template = MillingResources.Template,
            poses = new PosePlan(document.Units, placements), document.Diagnostics,
            geometryChecked = false, kinematicsChecked = false
        }, Json);
    }

    [McpServerTool(Name = "check_milling_export", ReadOnly = true),
     Description("Проверить входы для трёхосевой схемы Base → Y → X и Base → Z. Читает манифест, OSD и BMP при заданной карточке. Возвращает inputsAccepted, blockers и план копирования. Файлы не создаёт.")]
    public static async Task<string> CheckMillingExport(
        [Description("Полный локальный путь к *.mm.json с units=mm и SHA-256 моделей")] string path,
        [Description("Объект с nodes и bindings как в preview_machine_layout." + PinDescription)] JsonElement layout,
        [Description("Объект с units=mm и placements как в preview_machine_placements.")] JsonElement poses,
        CancellationToken cancellationToken,
        [Description("Оси X, Y, Z, для которых допустим исправный OSD без сетки только в прямом назначении.")] string[]? allowEmptyAxes = null,
        [Description(FixedDescription)] string[]? fixedNodeIds = null,
        [Description(MillingCard.Description)] JsonElement? card = null,
        RequestContext<CallToolRequestParams>? context = null,
        [Description("Только вместе с assemblyPoses. " + PointsDescription)] JsonElement? referencePoints = null,
        [Description("Только вместе с referencePoints. " + AssemblyDescription)] JsonElement? assemblyPoses = null)
    {
        var (plan, _) = await PrepareExport(path, layout, poses, cancellationToken, allowEmptyAxes, fixedNodeIds,
            Argument(nameof(card), card, context), Argument(nameof(referencePoints), referencePoints, context),
            Argument(nameof(assemblyPoses), assemblyPoses, context));
        return plan;
    }

    internal static async Task<(string Plan, MillingCard? Preview)> PrepareExport(string path, JsonElement layout,
        JsonElement poses, CancellationToken cancellationToken, string[]? allowEmptyAxes, string[]? fixedNodeIds,
        JsonElement card, JsonElement referencePoints = default, JsonElement assemblyPoses = default)
    {
        var document = await ReadManifest(path, cancellationToken, layout);
        var (nodes, assignments) = BindLayout(document, layout);
        var matrices = BindPoses(document, assignments, poses);
        Dictionary<string, string> children;
        ReferencePlan? reference = null;
        if (referencePoints.ValueKind != JsonValueKind.Undefined || assemblyPoses.ValueKind != JsonValueKind.Undefined)
        {
            if (referencePoints.ValueKind == JsonValueKind.Undefined || assemblyPoses.ValueKind == JsonValueKind.Undefined)
                throw new McpException("REFERENCE_PAIR_REQUIRED");
            children = RequireMillingLayout(nodes, assignments, fixedNodeIds);
            reference = LocalizeAssembly(document.Units, assignments, referencePoints, assemblyPoses, matrices);
        }
        else children = FixedImages(assignments, fixedNodeIds);
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var axis in allowEmptyAxes ?? [])
            if (axis is not ("X" or "Y" or "Z") || !allowed.Add(axis)
                || !assignments.Any(a => a.Target == axis && !children.ContainsKey(a.NodeId)))
                throw new McpException("EMPTY_AXIS_TARGET");
        bool AllowsEmpty(Assignment a) => allowed.Contains(a.Target) && !children.ContainsKey(a.NodeId);
        var preview = card.ValueKind == JsonValueKind.Undefined ? null :
            await MillingCard.Read(path, card, cancellationToken);
        var sizes = new Dictionary<string, int>(StringComparer.Ordinal);
        var (models, _) = await InspectModels(path, document, cancellationToken,
            (model, bytes) => sizes[model] = MillingImage.CheckInput(bytes), allowed.Count > 0 || children.Count > 0);
        var byPath = models.ToDictionary(m => m.Path, StringComparer.Ordinal);
        static bool Empty(ModelResult model) => model.Status == "OSD_NO_PRIMITIVES" ||
            model.Status == "ok" && model.Mesh is { } mesh && mesh.GetProperty("vertices").GetInt32() == 0;
        var hashes = document.Models.ToDictionary(m => m.Path, m => m.Sha256, StringComparer.Ordinal);
        var blockers = new List<string>();
        if (!IsMillingTree(nodes)) blockers.Add("TEMPLATE_TREE");
        if (HasRepeatedTarget(assignments, children)) blockers.Add("TARGET_REUSED");
        if (document.Diagnostics.Length > 0) blockers.Add("SOURCE_DIAGNOSTICS");
        if (models.Any(m => m.Ch == "error")) blockers.Add("CH_ERROR");
        if (models.Any(m => m.Status is not ("ok" or "OSD_NO_PRIMITIVES"))) blockers.Add("MODEL_UNAVAILABLE");
        if (models.Any(m => m.Status == "ok" && m.Mesh is null) ||
            assignments.Any(a => Empty(byPath[a.Model]) && !AllowsEmpty(a)))
            blockers.Add("EMPTY_MESH");
        if (children.Count > 0 && assignments.Sum(a => (long)sizes.GetValueOrDefault(a.Model)) > MillingImage.MaxTotalBytes)
            blockers.Add("IMAGE_BYTES");
        object ExportRow(Assignment a)
        {
            string? fixedId = children.GetValueOrDefault(a.NodeId);
            string image = $"Images/{fixedId ?? a.Target}.osd";
            var matrixRowMajor = matrices[a.NodeId];
            var sha256 = hashes[a.Model];
            var model = byPath[a.Model];
            string status = AllowsEmpty(a) && Empty(model) ? "EMPTY_AXIS" : model.Status;
            if (children.Count == 0)
                return new { a.NodeId, a.Model, a.Target, matrixRowMajor, sha256, status, model.Ch, image };
            return new { a.NodeId, a.Model, a.Target, matrixRowMajor, sha256, status, model.Ch, image, fixedId };
        }
        var report = new
        {
            schema = "mm.milling-export-check/1", template = MillingResources.Template,
            inputsAccepted = blockers.Count == 0, blockers, document.Units, nodes,
            assignments = assignments.Select(ExportRow),
            document.Diagnostics, chChecked = false, kinematicsChecked = false
        };
        if (reference == null && preview == null) return (JsonSerializer.Serialize(report, Json), null);
        var result = JsonSerializer.SerializeToNode(report, Json)!.AsObject();
        if (reference != null) result["reference"] = JsonSerializer.SerializeToNode(ReferenceFrames(reference), Json);
        if (preview != null) result["card"] = JsonSerializer.SerializeToNode(new
        {
            image = MillingCard.Output, group = "Milling", preview.Sha256, preview.Width, preview.Height
        }, Json);
        return (result.ToJsonString(), preview);
    }

    internal static bool IsRigid(double[] m) => IsRigid(m, 1e-9);

    internal static bool IsRigid(double[] m, double tolerance)
    {
        if (m.Length != 16 || !m.All(double.IsFinite) ||
            m[12] != 0 || m[13] != 0 || m[14] != 0 || m[15] != 1) return false;
        for (int i = 0; i < 3; i++)
        for (int j = i; j < 3; j++)
        {
            double dot = m[i] * m[j] + m[i + 4] * m[j + 4] + m[i + 8] * m[j + 8];
            if (!double.IsFinite(dot) || Math.Abs(dot - (i == j ? 1 : 0)) > tolerance) return false;
        }
        double determinant = m[0] * (m[5] * m[10] - m[6] * m[9])
                           - m[1] * (m[4] * m[10] - m[6] * m[8])
                           + m[2] * (m[4] * m[9] - m[5] * m[8]);
        return Math.Abs(determinant - 1) <= tolerance;
    }

    [McpServerTool(Name = "inspect_machine_layout", ReadOnly = true),
     Description("Проверить привязки Base, X, Y, Z и прочитать уникальные OSD по SHA-256. Сверить geometryChecked, units, assemblyComplete и diagnostics. Не проверяет CH или кинематику.")]
    public static async Task<string> InspectMachineLayout(
        [Description("Полный локальный путь к файлу *.mm.json рядом с OSD")] string path,
        [Description("Как в preview_machine_layout. Объект с nodes [{id,parent}] и bindings [{nodeId,target}]." + PinDescription)] JsonElement layout,
        CancellationToken cancellationToken)
    {
        var document = await ReadManifest(path, cancellationToken, layout);
        var (nodes, assignments) = BindLayout(document, layout);
        var (models, complete) = await InspectModels(path, document, cancellationToken);
        var byPath = models.ToDictionary(m => m.Path, StringComparer.Ordinal);
        return JsonSerializer.Serialize(new
        {
            schema = "mm.layout-inspection/1", document.Units, nodes,
            assignments = assignments.Select(a => new
            {
                a.NodeId, a.Model, a.Target, byPath[a.Model].Status
            }),
            models, document.Diagnostics, assemblyComplete = complete,
            geometryChecked = models.All(m => m.Status == "ok" && m.Mesh is { } mesh &&
                mesh.GetProperty("vertices").GetInt32() > 0),
            millimetresDeclared = document.Units == "mm", chChecked = false, kinematicsChecked = false
        }, Json);
    }

    [McpServerTool(Name = "inspect_assembly", ReadOnly = true),
     Description("Проверить сборку из mm.assembly/1, ссылки, SHA-256 и сетки OSD средствами MCP. В ответе смотреть complete и статусы каждой модели. CH и движения не проверяются.")]
    public static async Task<string> InspectAssembly(
        [Description("Полный локальный путь к файлу *.mm.json рядом с OSD")] string path,
        CancellationToken cancellationToken)
    {
        var document = await ReadManifest(path, cancellationToken);
        var (models, complete) = await InspectModels(path, document, cancellationToken);
        return JsonSerializer.Serialize(new
        {
            schema = "mm.inspection/1", complete, document.Units, document.Nodes, models, document.Diagnostics
        }, Json);
    }

    private static async Task<(List<ModelResult> Models, bool Complete)> InspectModels(
        string path, Manifest document, CancellationToken cancellationToken,
        Action<string, ReadOnlySpan<byte>>? verify = null, bool verifyMetadata = false)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;

        var results = new List<ModelResult>(document.Models.Length);
        bool complete = document.Diagnostics.Length == 0 && document.Models.Length > 0;
        foreach (var model in document.Models)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string status;
            JsonElement? mesh = null;
            try
            {
                if (model.Sha256 == null) status = "MISSING_AT_EXPORT";
                else
                {
                    var absolute = LocalFile(folder, model.Path);
                    var response = await MachineTools.ReadOsd(absolute, model.Sha256, cancellationToken,
                        verify == null ? null : bytes => verify(model.Path, bytes), verifyMetadata);
                    mesh = JsonSerializer.Deserialize<JsonElement>(response);
                    status = "ok";
                }
            }
            catch (McpException ex) { status = ex.Message.Split(':')[0]; }
            catch (FileNotFoundException ex) when (ex.FileName?.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) == true)
            { status = "READER_UNAVAILABLE"; }
            catch (FileNotFoundException) { status = "FILE_NOT_FOUND"; }
            catch (DirectoryNotFoundException) { status = "FILE_NOT_FOUND"; }
            catch (InvalidDataException) { status = "OSD_INVALID"; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { status = "READ_FAILED"; }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            { status = "READER_FAILED"; }
            results.Add(new ModelResult(model.Path, model.Ch, status, mesh));
            complete &= status == "ok" && model.Ch != "error";
        }
        return (results, complete);
    }

    internal static string LocalFile(string folder, string relative)
    {
        var current = folder;
        foreach (var part in relative.Split('/'))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new McpException("MODEL_LINK");
        }
        return current;
    }

    private static void Validate(Manifest doc)
    {
        if (doc.Schema != "mm.assembly/1" || doc.Units is not ("unknown" or "mm") ||
            doc.Models.Length > StepWorker.ModelLimit || doc.Nodes.Length is < 1 or > StepWorker.NodeLimit ||
            doc.Diagnostics.Any(d => d == null || string.IsNullOrWhiteSpace(d.Code) || d.Line is <= 0))
            throw new McpException("ASSEMBLY_FORMAT");

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unused = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in doc.Models)
        {
            if (asset == null || !paths.Add(asset.Path) ||
                asset.Ch is not ("ok" or "error" or "not_requested") ||
                asset.Sha256 != null && !Regex.IsMatch(asset.Sha256, @"\A[0-9a-f]{64}\z") ||
                !asset.Path.EndsWith(".osd", StringComparison.OrdinalIgnoreCase) ||
                asset.Path.Contains('\\') || asset.Path.Contains(':') ||
                asset.Path.Split('/').Any(s => s is "" or "." or ".." || s.EndsWith('.') || s.EndsWith(' ') ||
                    s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    Regex.IsMatch(s, @"^(?:con|nul|prn|aux|com[1-9¹²³]|lpt[1-9¹²³]) *(?:\.|$)", RegexOptions.IgnoreCase)))
                throw new McpException("ASSEMBLY_MODEL");
            asset.Appearance?.Validate();
            unused.Add(asset.Path);
        }
        var keys = new HashSet<string>(unused, StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in doc.Nodes)
        {
            if (node == null || (node.Parent == null
                ? ids.Count != 0 || node.Id != ""
                : !ids.Contains(node.Parent) || !node.Id.StartsWith(node.Parent, StringComparison.Ordinal)
                    || !Regex.IsMatch(node.Id[node.Parent.Length..], @"\A/Items/(0|[1-9][0-9]*)\z"))
                || !ids.Add(node.Id) || (node.Model != null && !keys.Contains(node.Model)))
                throw new McpException("ASSEMBLY_NODE");
            if (node.Model != null) unused.Remove(node.Model);
        }
        if (unused.Count > 0) throw new McpException("ASSEMBLY_UNUSED_MODEL");
    }
}
