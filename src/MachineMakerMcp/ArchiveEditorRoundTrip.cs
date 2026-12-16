using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    internal static Task<byte[]> SnapshotEditorRoundtripXml(string path, string sha, CancellationToken token) =>
        Snapshot(path, sha.ToLowerInvariant(), token, ".xml", limit: LinksXmlLimit);

    [McpServerTool(Name = "prepare_archive_editor_roundtrip", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Подготовить полную копию одного явного механизма из проверенного .mma/.mmm MCP для правки в MM19. Выдаёт .mma и отдельный XML с геометрией. Независимые B1/B2 имеют исходные рамы в явной токарно-фрезерной компоновке. Сохраните из MM19 XML, затем передайте mergeArguments и хеш изменённого XML в merge_archive_editor_roundtrip.")]
    public static async Task<string> PrepareArchiveEditorRoundtrip(string path, string sourceSha256, CancellationToken cancellationToken)
    {
        var (archive, _) = await AssemblyArchive.NativeLoad(path, sourceSha256, cancellationToken);
        return await archive.PrepareEditorRoundtrip(sourceSha256, path, cancellationToken);
    }

    [McpServerTool(Name = "merge_archive_editor_roundtrip", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Перенести из XML MM19 изменения родителей, рам, осей и номеров существующих держателей в оригинальный .mma/.mmm MCP. Передайте mergeArguments из prepare_archive_editor_roundtrip, editedPath и editedSha256. Опционально settings=['arcs.enabled'] для явных скалярных настроек из XML. Каналы и геометрия берутся из оригинала. Поворот рамы переносится в локальную матрицу OSD.")]
    public static async Task<string> MergeArchiveEditorRoundtrip(string path, string sourceSha256,
        string sessionPath, string sessionSha256, string editedPath, string editedSha256,
        CancellationToken cancellationToken, string[]? settings = null,
        [Description("Явное соответствие ID исходного узла и его ID в сохранённом XML, если редактор переименовал узел. Пример {Mount:'Mount2'}. Исходные идентификаторы сохраняются.")]
        Dictionary<string, string>? nodeAliases = null,
        [Description("Переносить поворот рамы вокруг собственного направления оси в локальные рамы её потомков. false оставляет исходную договорённость об ориентации рамы при сохранении центра, направления оси и пределов.")]
        bool transferRotaryRoll = true,
        [Description("ID поворотных узлов, центр которых меняли в панели кинематики MM19 в системе маркера. Для них восстанавливается локальная рама относительно механического родителя. Пример ['AxisB2'].")]
        string[]? rotaryMarkerFrames = null,
        [Description("Переносить Priority и Order осей. По умолчанию сохраняются исходные значения, поскольку MM19 может пересчитать их при записи.")]
        bool transferAxisScheduling = false)
    {
        var (archive, _) = await AssemblyArchive.NativeLoad(path, sourceSha256, cancellationToken);
        return await archive.MergeEditorRoundtrip(sourceSha256, path, sessionPath, sessionSha256,
            editedPath, editedSha256, settings ?? [], nodeAliases ?? [], transferRotaryRoll, rotaryMarkerFrames ?? [],
            transferAxisScheduling, cancellationToken);
    }
}

internal sealed partial class AssemblyArchive
{
    private const string EditorSessionSchema = "mm.archive-editor-roundtrip/1";
    private sealed record EditorSession(string Schema, string SourceSha256, string BaselineSha256, Guid EditorAssemblyGuid);

    private ArchiveSource EditorSource(string sha)
    {
        var source = SourceFor(sha, 0, out int count);
        if (count != 1 || source.FixedPose != null || source.CoupledDrives != null || source.RotaryDrivers.Length != 0)
            throw Error("EDITOR_ROUNDTRIP_SOURCE: expected one mechanism with an explicit editable tree");
        var tree = source.PreviewTree();
        if (tree.NativeSwiss || tree.Group is not ("Swiss" or "Milling" or "Turning" or "MillTurn") ||
            tree.Nodes.Any(n => n.Drive != null))
            throw Error("EDITOR_ROUNDTRIP_SOURCE: expected explicit independent axes");
        return source;
    }

    private static JsonObject EditorInput(JsonElement definition)
    {
        var input = JsonNode.Parse(definition.GetRawText())!.AsObject();
        if (input["nodes"] is not JsonArray || input.ContainsKey("edits"))
            throw Error("EDITOR_ROUNDTRIP_SOURCE: expected authored nodes without a pending edits list");
        return input;
    }

    internal async Task<string> PrepareEditorRoundtrip(string sha, string inputPath, CancellationToken token)
    {
        var source = EditorSource(sha);
        var images = StepImageDirectory.CreateKinematicDraft();
        try
        {
            var input = ExtractSource(source, images, token);
            var authored = EditorInput(input);
            var projection = JsonNode.Parse(await Assemble(input, null, null, EditorHasCh(), token, includeScheme: true))!;
            string archivePath = projection["path"]!.GetValue<string>();
            string archiveSha = projection["sha256"]!.GetValue<string>();
            var (archive, _) = await NativeLoad(archivePath, archiveSha, token);
            var baseline = archive.RequireCompiledScheme(archiveSha, 0);
            var before = OsdTools.EditorRoundtripMachine(baseline);
            OsdTools.ValidateEditorRoundtripNodes(before, authored);
            var guid = Guid.Parse(RequiredGuid(Child(archive.xml.Root, "Guid")));
            var session = new EditorSession(EditorSessionSchema, digest, Hash(baseline), guid);
            var folder = StepImageDirectory.CreateKinematicDraft();
            try
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(session, Json);
                string sessionSha256 = Hash(bytes);
                folder.Write("baseline.xml", baseline, session.BaselineSha256);
                folder.Write("session.json", bytes, sessionSha256);
                return JsonSerializer.Serialize(new
                {
                    schema = EditorSessionSchema,
                    editorProject = new { path = archivePath, sha256 = archiveSha, mode = Child(archive.xml.Root, "Mode")!.Value },
                    editorXml = projection["scheme"],
                    mergeArguments = new { path = Path.GetFullPath(inputPath), sourceSha256 = digest,
                        sessionPath = Path.Combine(folder.Path, "session.json"), sessionSha256 },
                    editorVerified = false
                }, Json);
            }
            catch { folder.Cleanup(); throw; }
        }
        finally { images.Cleanup(); }
    }

    internal async Task<string> MergeEditorRoundtrip(string sha, string originalPath, string sessionPath, string sessionSha,
        string editedPath, string editedSha, string[] settings, Dictionary<string, string> nodeAliases, bool transferRotaryRoll,
        string[] rotaryMarkerFrames, bool transferAxisScheduling, CancellationToken token)
    {
        var source = EditorSource(sha);
        if (string.IsNullOrWhiteSpace(sessionSha) || string.IsNullOrWhiteSpace(editedSha))
            throw Error("EDITOR_ROUNDTRIP_DIGEST");
        if (settings.Length > 64 || settings.Distinct(StringComparer.Ordinal).Count() != settings.Length)
            throw Error("EDITOR_ROUNDTRIP_SETTINGS");
        var markerNodes = rotaryMarkerFrames.ToHashSet(StringComparer.Ordinal);
        if (markerNodes.Count != rotaryMarkerFrames.Length || markerNodes.Count > 64 || markerNodes.Any(string.IsNullOrWhiteSpace))
            throw Error("EDITOR_ROUNDTRIP_MARKER_NODES");
        sessionPath = LocalSnapshot.LocalPath(sessionPath, "MMA_EDITOR_SESSION");
        var bytes = await OsdTools.Snapshot(sessionPath, sessionSha.ToLowerInvariant(), token, ".json", limit: 8192);
        EditorSession? session;
        try { session = JsonSerializer.Deserialize<EditorSession>(bytes, Json); }
        catch (JsonException) { throw Error("EDITOR_ROUNDTRIP_SESSION"); }
        if (session?.Schema != EditorSessionSchema || session.SourceSha256 != digest ||
            string.IsNullOrWhiteSpace(session.BaselineSha256) || session.EditorAssemblyGuid == Guid.Empty)
            throw Error("EDITOR_ROUNDTRIP_SESSION");
        var baseline = await OsdTools.SnapshotEditorRoundtripXml(Path.Combine(Path.GetDirectoryName(sessionPath)!, "baseline.xml"),
            session.BaselineSha256, token);
        var revised = await OsdTools.SnapshotEditorRoundtripXml(editedPath, editedSha, token);
        var before = OsdTools.EditorRoundtripMachine(baseline);
        var after = OsdTools.EditorRoundtripMachine(revised);
        OsdTools.CheckRoundtripIdentity(before, after, session.EditorAssemblyGuid);

        var images = StepImageDirectory.CreateKinematicDraft();
        try
        {
            var input = EditorInput(ExtractSource(source, images, token));
            var nodeChanges = OsdTools.ApplyEditorRoundtrip(before, after, input, nodeAliases, transferRotaryRoll,
                markerNodes, transferAxisScheduling, token, out var diagnostics, out var imageDeltas);
            await OsdTools.ApplyEditorRoundtripImages(input, nodeChanges, imageDeltas, images, token);
            var settingChanges = new JsonObject();
            foreach (string key in settings)
            {
                var (group, field) = SelectedSetting(key);
                var next = OsdTools.ReadEditorTransferSetting(after, field) ?? throw Error("EDITOR_ROUNDTRIP_SETTING_MISSING: " + key);
                if (Equals(OsdTools.ReadEditorTransferSetting(before, field), next)) continue;
                settingChanges[group] ??= new JsonObject();
                settingChanges[group]![field.Key] = JsonSerializer.SerializeToNode(next);
            }

            if (nodeChanges.Count == 0 && settingChanges.Count == 0)
                return JsonSerializer.Serialize(new { status = "noChanges", path = Path.GetFullPath(originalPath), sha256 = digest,
                    nodeChanges, settingChanges, diagnostics }, Json);

            var definition = JsonSerializer.SerializeToElement(input);
            if (settingChanges.Count != 0) definition = PatchMachineSettings(definition, JsonSerializer.SerializeToElement(settingChanges));
            var result = mechanism
                ? await OsdTools.CreateMmmMechanism(definition, token, EditorHasCh(), includeScheme: true, splitSwissGraph: source.SplitSwissGraph)
                : await Assemble(definition, null, Child(xml.Root, "Name")?.Value, EditorHasCh(), token, includeScheme: true,
                    splitSwissGraph: source.SplitSwissGraph, primaryPlacement: EditorAssemblyPlacement());
            var output = JsonNode.Parse(result)!.AsObject();
            output["status"] = "merged";
            output["nodeChanges"] = nodeChanges;
            output["settingChanges"] = settingChanges;
            output["diagnostics"] = diagnostics;
            return output.ToJsonString();
        }
        finally { images.Cleanup(); }
    }

    private bool EditorHasCh() => files.Keys.Any(k => Asset(Key(k)) && k.EndsWith(".ch", StringComparison.OrdinalIgnoreCase));

    private double[] EditorAssemblyPlacement()
    {
        var ids = Objects(xml.Root!);
        var owner = Resolve(Child(xml.Root, "Mechanisms")!.Elements().Single(), ids);
        return LocationOf(new XElement("Node", new XElement(BaseFrame(owner, ids))));
    }
}
