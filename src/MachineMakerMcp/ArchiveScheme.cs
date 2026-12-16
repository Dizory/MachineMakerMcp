using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    internal static async Task<(JsonElement Draft, byte[] Xml)> CompileArchiveScheme(JsonElement definition,
        Guid id, bool generateCh, CancellationToken token, JsonElement? coupledDrives = null,
        KinematicCoupledDrive.Compilation? compilation = null)
    {
        if (definition.TryGetProperty("template", out _)) throw new McpException("MMM_SCHEME_TEMPLATE");
        var input = ArchiveGraph.ExportDefinition(definition, out var explicitSwiss);
        if (coupledDrives is { } laws) compilation ??= KinematicCoupledDrive.Expand(input, laws, token);
        var plan = await PrepareKinematics(compilation?.Definition ?? input, "MM_" + id.ToString("N"), id, generateCh, token, editorReady: true);
        var draft = JsonSerializer.SerializeToElement(await WriteKinematicDraft(input, generateCh, true,
            generateCh ? 2 : 1, true, 1, token, prepared: (id, plan), coupledDrives: coupledDrives,
            preserveDriveSource: coupledDrives.HasValue, compiledDrives: compilation), JsonSerializerOptions.Web);
        var xml = await Snapshot(draft.GetProperty("path").GetString()!, draft.GetProperty("sourceSha256").GetString(),
            token, ".xml", limit: LinksXmlLimit);
        if (explicitSwiss)
        {
            var projection = JsonNode.Parse(draft.GetRawText())!.AsObject();
            projection["archiveProjection"] = "SwissType2FBMachineToExplicitTree";
            draft = JsonSerializer.SerializeToElement(projection);
        }
        return (draft, xml);
    }

    [McpServerTool(Name = "preview_archive_kinematics", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Рассчитать позы механизма из сохранённого в .mma/.mmm исходного дерева MCP. poses — массив наборов координат по адресам, например [{A:0},{A:30}]. index с нуля. Расчёт в системе механизма, без внешнего размещения и запуска CAM.")]
    public static async Task<string> PreviewArchiveKinematics(string path, string sourceSha256, JsonElement poses,
        CancellationToken cancellationToken, int index = 0)
    {
        var data = await AssemblyArchive.Load(path, cancellationToken, Path.GetExtension(path).Equals(".mmm", StringComparison.OrdinalIgnoreCase));
        return data.PreviewSource(sourceSha256, index, poses, cancellationToken);
    }

    [McpServerTool(Name = "export_archive_scheme", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Собрать XML и ZIP с OSD из исходного дерева одного механизма .mma/.mmm MCP. index с нуля. Применяется локальная система механизма. Внешнее размещение в сборке и другие механизмы в ZIP не входят.")]
    public static async Task<string> ExportArchiveScheme(string path, string sourceSha256, CancellationToken cancellationToken,
        int index = 0, bool generateCh = false)
    {
        var data = await AssemblyArchive.Load(path, cancellationToken, Path.GetExtension(path).Equals(".mmm", StringComparison.OrdinalIgnoreCase));
        return await data.ExportSource(sourceSha256, index, generateCh, cancellationToken);
    }

    [McpServerTool(Name = "rebuild_archive_mechanism", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Заново создать один механизм из .mma/.mmm MCP в том же формате вместе с XML и ZIP. axes — изменения по адресам, например {B1:{max:70},B2:{min:0,max:90}}. Доступны min, max, home, design, control, increment, hasBrake. Для сложного привода archivePose меняет фиксированную позу. Остальные механизмы сборки и внешнее размещение не переносятся. index с нуля.")]
    public static async Task<string> RebuildArchiveMechanism(string path, string sourceSha256, CancellationToken cancellationToken,
        JsonElement? axes = null, JsonElement? archivePose = null, int index = 0, bool? generateCh = null,
        [Description("Изменения machineSettings по группам. Поле null убирает переопределение. Массивы заменяются целиком.")] JsonElement? machineSettings = null,
        [Description("Снять фиксацию archivePose и построить связанные оси, если их допускает граф MM19.")] bool restoreMotion = false,
        [Description("Использовать поворотную команду для линейной оси в редакторе, 1° на 1 мм. Без параметра сохраняется режим исходного архива.")] bool? rotaryDriver = null,
        [Description("Полная замена drive по ID существующего ведомого узла. Пример {Ram:{source:'Cam',law:{type:'polynomial',coefficients:[0,0,1]}}}.")] JsonElement? drives = null,
        [Description("Расчёт движения в MCP по исходным законам, с неподвижной позой в редакторе. restoreMotion возвращает построение графа MM19.")] bool? exactMotion = null,
        [Description("Полная замена связей нескольких входов по формату compile_coupled_drives. Без параметра сохраняются исходные законы. Пустой массив снимает связи.")] JsonElement? coupledDrives = null)
    {
        var data = await AssemblyArchive.Load(path, cancellationToken, Path.GetExtension(path).Equals(".mmm", StringComparison.OrdinalIgnoreCase));
        return await data.RebuildSource(sourceSha256, index, axes, archivePose, generateCh, cancellationToken,
            machineSettings, restoreMotion, rotaryDriver, drives, exactMotion, coupledDrives: coupledDrives);
    }
}

internal sealed partial class AssemblyArchive
{
    internal string PreviewSource(string sha, int index, JsonElement poses, CancellationToken token)
    {
        var source = SourceFor(sha, index, out _);
        if (source.IsDeltaRobot) throw Error("DELTA_PREVIEW: use solve_delta_kinematics with solverArguments from reopen_archive_definition");
        var tree = source.PreviewTree();
        if (poses.ValueKind != JsonValueKind.Array || poses.GetArrayLength() is < 1 or > 1024 ||
            (long)poses.GetArrayLength() * tree.Nodes.Length > 10000) throw Error("POSE_COUNT");
        var frames = new List<object>();
        var evaluator = source.CoupledDrives is { } laws ? new KinematicCoupledDrive.Evaluator(tree, laws, token) : null;
        foreach (var pose in poses.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (pose.ValueKind != JsonValueKind.Object) throw Error("POSE_FORMAT");
            var coupled = evaluator?.Evaluate(pose);
            frames.Add(KinematicPoses.Preview(tree, coupled?.Positions ?? source.ClosedMotion?.SolvePose(tree, pose, token) ?? pose,
                coupledPositions: coupled?.Derived));
        }
        return JsonSerializer.Serialize(new { scope = "authoredMechanism", sourceSha256 = digest, index,
            source.FixedPose, frames, camVerified = false }, Json);
    }

    private JsonElement ExtractSource(ArchiveSource source, StepImageDirectory folder, CancellationToken token) =>
        source.Extract(files.Where(p => Asset(Key(p.Key)) &&
            p.Key.EndsWith(".osd", StringComparison.OrdinalIgnoreCase)).Select(p => p.Value), folder, token);

    internal async Task<string> RebuildSource(string sha, int index, JsonElement? axes, JsonElement? archivePose,
        bool? generateCh, CancellationToken token, JsonElement? machineSettings = null, bool restoreMotion = false,
        bool? rotaryDriver = null, JsonElement? drives = null, bool? exactMotion = null,
        ArchiveSource? recovered = null, JsonElement? coupledDrives = null)
    {
        if (restoreMotion && (archivePose.HasValue || exactMotion == true)) throw Error("POSE_CONFLICT");
        var source = recovered ?? SourceFor(sha, index, out _);
        coupledDrives ??= source.CoupledDrives;
        bool release = coupledDrives is { ValueKind: JsonValueKind.Array } array && array.GetArrayLength() == 0;
        if (release)
        {
            if (source.CoupledDrives == null || archivePose.HasValue || exactMotion == true || rotaryDriver == true)
                throw Error("COUPLED_RELEASE");
            coupledDrives = null;
            restoreMotion = true;
        }
        if (source.ClosedMotion != null && (restoreMotion || exactMotion == false)) throw Error("CLOSED_MOTION_REQUIRES_SOLVER");
        var folder = StepImageDirectory.CreateKinematicDraft();
        try
        {
            var input = ExtractSource(source, folder, token);
            if (machineSettings.HasValue) input = PatchMachineSettings(input, machineSettings.Value);
            if (drives.HasValue)
            {
                var authored = JsonNode.Parse(input.GetRawText())!.AsObject();
                if (authored["nodes"] is not JsonArray nodes) throw Error("DRIVE_TARGET");
                var driven = nodes.OfType<JsonObject>().Where(n => n["drive"] is JsonObject)
                    .ToDictionary(n => n["id"]!.GetValue<string>(), StringComparer.Ordinal);
                var updates = KinematicTree.Fields(drives.Value, "drives", driven.Keys.ToArray());
                foreach (var (id, drive) in updates.Where(p => p.Value.ValueKind != JsonValueKind.Undefined))
                {
                    if (drive.ValueKind != JsonValueKind.Object) throw Error("DRIVE_TARGET");
                    driven[id]["drive"] = JsonNode.Parse(drive.GetRawText(), documentOptions: new() { AllowDuplicateProperties = false });
                }
                input = JsonSerializer.SerializeToElement(authored);
            }
            if (axes.HasValue)
            {
                var tree = KinematicTree.ForPreview(ArchiveGraph.SchemeInput(input, out _));
                if (ArchiveGraph.IsSpecializedRobot(tree))
                    tree = KinematicTree.Parse(KinematicRobotLayout.DrivenFromArchive(input));
                var addresses = tree.Nodes.Where(n => n.Address != null).Select(n => n.Address!).ToArray();
                var edits = KinematicTree.Fields(axes.Value, "axes", addresses);
                var draft = JsonNode.Parse(input.GetRawText())!.AsObject();
                foreach (var (address, edit) in edits.Where(pair => pair.Value.ValueKind != JsonValueKind.Undefined))
                {
                    var fields = KinematicTree.Fields(edit, "axes." + address, "min", "max", "home", "design",
                        "control", "increment", "hasBrake", "priority", "order");
                    var node = tree.NativeSwiss ? draft["swiss"]?["axes"]?[address] :
                        draft["nodes"]!.AsArray().SingleOrDefault(n => n?["address"]?.GetValue<string>() == address);
                    if (node == null) throw Error("AXIS_TARGET");
                    foreach (var (key, value) in fields.Where(pair => pair.Value.ValueKind != JsonValueKind.Undefined))
                        node[key] = JsonNode.Parse(value.GetRawText());
                }
                input = JsonSerializer.SerializeToElement(draft);
            }
            bool hulls = generateCh ?? files.Keys.Any(k => Asset(Key(k)) && k.EndsWith(".ch", StringComparison.OrdinalIgnoreCase));
            bool exact = !restoreMotion && (exactMotion ?? source.ExactMotion);
            if (exact && rotaryDriver == true) throw Error("POSE_CONFLICT");
            var pose = restoreMotion ? null : archivePose ?? (source.ExactMotion && !exact ? null : source.FixedPose);
            bool includeScheme = source.RecoveredIncludeScheme ?? (source.IsDeltaRobot ? source.CompiledScheme != null :
                (!exact || source.ExactMotion && source.CompiledScheme != null));
            bool adapter = rotaryDriver ?? (!release && !pose.HasValue && source.RotaryDrivers.Length > 0);
            return mechanism
                ? await OsdTools.CreateMmmMechanism(input, token, hulls, includeScheme, pose, adapter && !exact, exact, source.SplitSwissGraph, source.ClosedMotion, coupledDrives)
                : await OsdTools.CreateMmaProject(token, input, generateCh: hulls, includeScheme: includeScheme, archivePose: pose,
                    rotaryDriver: adapter && !exact, exactMotion: exact, splitSwissGraph: source.SplitSwissGraph,
                    closedMotion: source.ClosedMotion, coupledDrives: coupledDrives);
        }
        finally { folder.Cleanup(); }
    }

    internal async Task<string> ExportSource(string sha, int index, bool generateCh, CancellationToken token)
    {
        if (!digest.Equals(sha, StringComparison.OrdinalIgnoreCase)) throw Error("DIGEST_MISMATCH");
        var root = xml.Root!;
        var owners = mechanism ? [root] : Child(root, "Mechanisms")!.Elements().ToArray();
        if ((uint)index >= (uint)owners.Length) throw Error("MECHANISM_INDEX");
        var owner = Resolve(owners[index], Objects(root));
        if (TypeName(owner) == "Delta" && version == 2)
            return (await WriteDeltaScheme(root, owner, files, generateCh, token)).Draft.GetRawText();
        var source = SourceFor(sha, index, out _);
        if (!Guid.TryParse(Child(owner, "GUID")?.Value, out var guid) || guid == Guid.Empty) throw Error("MECHANISM_GUID");
        var folder = StepImageDirectory.CreateKinematicDraft();
        try
        {
            var definition = ExtractSource(source, folder, token);
            // Rebuild using validated, locally extracted images. Never follow links from untrusted XML.
            var result = await OsdTools.CompileArchiveScheme(definition, guid, generateCh, token, source.CoupledDrives);
            return result.Draft.GetRawText();
        }
        finally { folder.Cleanup(); }
    }
}
