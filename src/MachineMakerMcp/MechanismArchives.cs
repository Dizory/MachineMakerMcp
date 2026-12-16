using System.ComponentModel;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "inspect_mmm_mechanism", ReadOnly = true, Idempotent = true),
     Description("Осмотреть библиотечный .mmm v1/v2. Вернёт тип механизма, SHA-256, редактируемые поля и вложенные OSD/CH.")]
    public static async Task<string> InspectMmmMechanism(string path, CancellationToken cancellationToken,
        string? filter = null, int offset = 0, int limit = 100) =>
        (await AssemblyArchive.Load(path, cancellationToken, true)).Inspect(filter, offset, limit);

    [McpServerTool(Name = "edit_mmm_mechanism", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Сохранить новую копию механизма .mmm с правками edits=[{id,expected,value}] и replacements=[{entry,path,sha256}]. regeneratePreview перестраивает PNG.")]
    public static async Task<string> EditMmmMechanism(string path, string sourceSha256, CancellationToken cancellationToken,
        JsonElement? edits = null, JsonElement? replacements = null, bool regeneratePreview = false) =>
        await (await AssemblyArchive.Load(path, cancellationToken, true))
            .SaveCopy(sourceSha256, edits, replacements, cancellationToken, regeneratePreview);

    [McpServerTool(Name = "extract_mmm_assets", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Извлечь выбранные OSD и CH по entries из inspect_mmm_mechanism в новый каталог. Файлы получают безопасные имена.")]
    public static async Task<string> ExtractMmmAssets(string path, string sourceSha256, string[] entries,
        CancellationToken cancellationToken) =>
        (await AssemblyArchive.Load(path, cancellationToken, true)).Extract(sourceSha256, entries, cancellationToken);

    [McpServerTool(Name = "create_mmm_mechanism", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Создать .mmm v2 из definition. includeScheme добавляет XML механизма и выдаёт отдельный ZIP с моделями. archivePose={A:30} фиксирует все оси в редакторе для сложных приводов, движение сохраняется в MCP. Поля schemeOnly относятся к XML-схеме.")]
    public static async Task<string> CreateMmmMechanism(JsonElement definition, CancellationToken cancellationToken,
        bool generateCh = false, bool includeScheme = false, JsonElement? archivePose = null,
        [Description("При includeScheme дать линейной оси с поворотными ведомыми звеньями служебный поворотный привод. В редакторе 1° соответствует 1 мм команды. XML остаётся линейным.")] bool rotaryDriver = false,
        [Description("Сохранить законы без аппроксимации и дополнительных адресов для sample_archive_motion. Граф MM19 при этом фиксирован в archivePose или home. Для движения только в MCP оставьте includeScheme=false.")] bool exactMotion = false,
        [Description("Граф SwissType2FBMachine из generate_split_swiss_layout. Для manual роль B принадлежит обратной головке, для independent роль B хранит B1, B2 остаётся отдельной осью.")] bool splitSwissGraph = false,
        [Description("Сохранить уравнения замыкания и пассивные оси {closures,axes,initialPositions?}. Расчёт в MCP без аппроксимации приводов, граф редактора фиксирован. Используйте includeScheme=false.")] ArchiveClosureSetup? closedMotion = null,
        [Description("Ведомые нескольких осей по формату compile_coupled_drives. Для развёрнутых звеньев задайте includeScheme. Для расчёта только в MCP задайте exactMotion.")] JsonElement? coupledDrives = null) =>
        AssemblyArchive.WriteNew(await ArchiveGraph.Build(definition, generateCh, cancellationToken, includeScheme, archivePose, rotaryDriver, exactMotion, splitSwissGraph, closedMotion, coupledDrives),
            true, cancellationToken);

    [McpServerTool(Name = "create_mma_project", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Создать .mma v2 из definition и/или mechanisms=[{path,sha256,placement?}] .mmm v2. placement — локальная матрица 4×4 по строкам. Для сборки только из файлов задайте name. includeScheme сохраняет XML для definition и выдаёт ZIP. Для независимых B1/B2 задайте явное дерево Swiss. archivePose={A:30} фиксирует все оси сложного привода в редакторе, движение сохраняется в MCP.")]
    public static Task<string> CreateMmaProject(CancellationToken cancellationToken, JsonElement? definition = null,
        JsonElement? mechanisms = null, string? name = null, bool generateCh = false, bool includeScheme = false,
        JsonElement? archivePose = null,
        [Description("При includeScheme дать линейной оси с поворотными ведомыми звеньями служебный поворотный привод. В редакторе 1° соответствует 1 мм команды. XML остаётся линейным.")] bool rotaryDriver = false,
        [Description("Сохранить законы без аппроксимации и дополнительных адресов для sample_archive_motion. Граф MM19 при этом фиксирован в archivePose или home. Для движения только в MCP оставьте includeScheme=false.")] bool exactMotion = false,
        [Description("Граф SwissType2FBMachine для manual или independent из generate_split_swiss_layout. swissLimits.path доступен для independent в сборке с одним механизмом. Для явной схемы включите includeScheme.")] bool splitSwissGraph = false,
        [Description("Сохранить уравнения замыкания и пассивные оси {closures,axes,initialPositions?}. Расчёт в MCP без аппроксимации приводов, граф редактора фиксирован. Используйте includeScheme=false.")] ArchiveClosureSetup? closedMotion = null,
        [Description("Ведомые нескольких осей по формату compile_coupled_drives. Для развёрнутых звеньев задайте includeScheme. Для расчёта только в MCP задайте exactMotion.")] JsonElement? coupledDrives = null) =>
        AssemblyArchive.Assemble(definition, mechanisms, name, generateCh, cancellationToken, includeScheme, archivePose, rotaryDriver, exactMotion, splitSwissGraph, closedMotion, coupledDrives: coupledDrives);

    [McpServerTool(Name = "export_mmm_mechanism", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Сохранить отдельный механизм из .mma в новый библиотечный .mmm. Индекс с нуля, внешние межмеханизмовые соединения отсоединяются.")]
    public static async Task<string> ExportMmmMechanism(string path, string sourceSha256, int index,
        CancellationToken cancellationToken) =>
        (await AssemblyArchive.Load(path, cancellationToken)).Export(sourceSha256, index, cancellationToken);
}

internal sealed partial class AssemblyArchive
{
    private static readonly XNamespace AssemblyNs = ArchiveGraph.Prefix + "Assets.Scripts.Serialization.AssemblyData";
    private static readonly XNamespace SettingsNs = ArchiveGraph.Model + ".Assembly";
    private static readonly XNamespace MechNs = ArchiveGraph.Mechanisms;
    private static readonly XNamespace ModelNs = ArchiveGraph.Model;
    private static readonly XNamespace Unity = ArchiveGraph.Prefix + "UnityEngine";

    internal static string WriteNew(ArchiveGraph.Built built, bool mechanism, CancellationToken token, int version = 2)
    {
        var (root, assets, schemeOnly, _) = built;
        // Imported mechanisms can be deeper than the ones we generate here.
        // Check the final container, including the two extra assembly levels.
        if (version == 2 && root.Descendants().Any(n => n.Ancestors().Take(64).Count() >= 64))
            throw Error("READER_DEPTH: the editor permits a graph depth of 64");
        var parts = mechanism ? [root] : Child(root, "Mechanisms")!.Elements().ToArray();
        var backups = WriteGraphRecipes(built, parts);
        string title = Child(root, mechanism ? "Caption" : "Name")?.Value ?? "";
        string? guid = Child(root, mechanism ? "GUID" : "Guid")?.Value;
        var index = Objects(root);
        // A cloned node mirrors its source command and is outside the native Nodes list.
        int axes = parts.Select(part => Resolve(part, index)).Sum(part => TypeName(part) == "Delta" ?
            ((int?)Child(part, "_armsCount") ?? 0) + 1 : (Child(part, "Nodes")?.Elements() ?? [])
            .Count(node => Child(ArchiveAxis(Resolve(node, index), index), "Address") != null));
        var robot = Child(parts[0], "RobotType")?.Value;
        var brand = robot ?? (TypeName(parts[0]) == "SwissType2FBMachine" ? "Swiss type Machine" : Child(parts[0], "Caption")?.Value);
        const string supportedVersion = "19.0.0.5";
        var files = new Dictionary<string, byte[]>(assets, StringComparer.OrdinalIgnoreCase)
        {
            ["Images\\"] = [],
            [version == 2 ? "mechanismDescription_v2.xml" : "mechanismDescription.xml"] =
                Encoding.UTF8.GetBytes(root.ToString(SaveOptions.DisableFormatting)),
            [mechanism ? "mechanism_marker.json" : "assembly_marker.json"] =
                JsonSerializer.SerializeToUtf8Bytes(new { serializerVersion = version }),
            [Params] = mechanism ? JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = TypeName(root),
                axesCount = axes,
                brand,
                robotType = robot,
                model = title.Replace('_', ' '),
                supportedVersion,
                guid
            }) :
                JsonSerializer.SerializeToUtf8Bytes(new
                {
                    type = "Assembly",
                    axesCount = axes,
                    brand,
                    model = title,
                    name = title,
                    supportedVersion,
                    guid,
                    mechanismsCount = parts.Length,
                    version = 1
                })
        };
        if (built.Sources.Count != 0)
        {
            string descriptionHash = Hash(files["mechanismDescription_v2.xml"]);
            string modelHash = ArchiveSource.ModelSet(files);
            foreach (var (ordinal, snapshot) in built.Sources)
            {
                files[ArchiveSource.Entry(ordinal)] = snapshot.Encode(descriptionHash, modelHash);
                if (snapshot.CompiledScheme is { } scheme) files[ArchiveSource.SchemeEntry(ordinal)] = scheme;
            }
        }
        files[PreviewEntry] = ArchivePreview.Render(root, files, token, out int previewBoundsOnly);
        if (files.Count > 8192 || files.Values.Any(b => b.Length > 128 * MiB) || files.Values.Sum(x => (long)x.Length) > ArchiveLimit)
            throw Error("SIZE");
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            foreach (var pair in files)
            {
                token.ThrowIfCancellationRequested();
                using var output = zip.CreateEntry(pair.Key, CompressionLevel.Fastest).Open();
                output.Write(pair.Value);
            }
        }
        if (buffer.Length > ArchiveLimit) throw Error("SIZE");
        byte[] bytes = buffer.ToArray();
        var check = new AssemblyArchive(bytes, token, mechanism);
        if (files.Any(p => !check.files[p.Key].AsSpan().SequenceEqual(p.Value))) throw Error("READBACK");
        var folder = StepImageDirectory.CreateKinematicDraft();
        try
        {
            string name = mechanism ? "mechanism.mmm" : "assembly.mma";
            folder.Write(name, bytes, check.digest);
            var swissLimits = !mechanism && parts.Length == 1 && built.Sources.GetValueOrDefault(0)?.SplitSwissGraph == true
                ? check.WriteSwissLimitsPage(built.Sources[0], token) : null;
            return JsonSerializer.Serialize(new
            {
                path = Path.Combine(folder.Path, name),
                swissLimits,
                sha256 = check.digest,
                project = check.Info(),
                axes,
                assets = assets.Count,
                schemeOnly,
                scheme = built.Sources.GetValueOrDefault(0)?.Draft, graphRecipes = backups,
                splitSwissGraph = built.Sources.Where(p => p.Value.SplitSwissGraph).Select(ArchiveGraph.DescribeSplitSwissGraph).ToArray(),
                rotaryDrivers = built.Sources.SelectMany(p => p.Value.RotaryDrivers.Select(d =>
                    new { index = p.Key, d.Address, d.Slide, d.DriverId, editorUnit = "deg", schemeUnit = "mm" })).ToArray(),
                exactMotion = built.Sources.Where(p => p.Value.ExactMotion).Select(p => new { index = p.Key,
                    engine = "MCP", editorMotion = false, tool = "sample_archive_motion" }).ToArray(),
                fixedPoses = built.Sources.Where(p => p.Value.FixedPose.HasValue)
                    .Select(p => new { index = p.Key, positions = p.Value.FixedPose, editorMotion = false }).ToArray(),
                archiveVerified = true,
                editorVerified = false,
                previewRegenerated = true,
                previewBoundsOnly
            }, Json);
        }
        catch { folder.Cleanup(); throw; }
    }

    private static Dictionary<string, XElement> Objects(XElement root) =>
        root.DescendantsAndSelf().Where(e => e.Attribute(References + "Id") != null)
            .ToDictionary(e => e.Attribute(References + "Id")!.Value);

    private static XElement Resolve(XElement? value, Dictionary<string, XElement> ids)
    {
        if (value == null) throw Error("MECHANISM_GRAPH");
        return value.Attribute(References + "Ref") is { } id ? ids[id.Value] : value;
    }

    private static XElement Pose(XName name, double[] frame)
    {
        using var data = new MemoryStream();
        ArchiveGraph.WritePose(data, frame);
        data.Position = 0;
        var pose = XElement.Load(data);
        return new XElement(name, pose.Elements());
    }

    private static XElement BaseFrame(XElement mechanism, Dictionary<string, XElement> ids)
    {
        var items = Child(mechanism, "Nodes")?.Elements() ?? [];
        return Resolve(Child(Resolve(items.FirstOrDefault(), ids), "Location"), ids);
    }

    private static void RemapAssets(XElement root, Dictionary<string, byte[]> from, Dictionary<string, byte[]> into,
        string prefix, ArchiveSource? recipe = null)
    {
        var source = from.Where(p => Asset(Key(p.Key))).ToDictionary(p => Key(p.Key), p => p.Value, StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in root.Descendants().Where(e => e.Name.LocalName is "FileName" or "CHFileName" &&
                     !e.HasElements && !string.IsNullOrEmpty(e.Value)))
        {
            string key = Key(name.Value);
            if (!source.TryGetValue(key, out var data)) throw Error("UNRESOLVED_ASSET");
            var stem = key[..^Path.GetExtension(key).Length];
            if (!names.TryGetValue(stem, out var slug)) names.Add(stem, slug = prefix + (names.Count + 1).ToString("D4"));
            name.Value = "Images\\" + slug + Path.GetExtension(key).ToLowerInvariant();
            into[name.Value] = data;
        }
        // The native robot graph uses a merged part. Carry the original spacer
        // surfaces only for the mechanism being inserted or exported.
        if (recipe == null) return;
        var required = recipe.OriginalModelHashes();
        int serial = 0;
        foreach (var (key, bytes) in source)
        {
            if (!key.StartsWith("Images/robot-source-", StringComparison.OrdinalIgnoreCase) ||
                !key.EndsWith(".osd", StringComparison.OrdinalIgnoreCase) || !required.Remove(Hash(bytes))) continue;
            into.Add($"Images\\robot-source-{prefix}{++serial:D4}.osd", bytes);
        }
    }

    internal static async Task<string> Assemble(JsonElement? definition, JsonElement? mechanisms, string? name,
        bool generateCh, CancellationToken token, bool includeScheme = false, JsonElement? archivePose = null,
        bool rotaryDriver = false, bool exactMotion = false, bool splitSwissGraph = false, ArchiveClosureSetup? closedMotion = null,
        double[]? primaryPlacement = null, JsonElement? coupledDrives = null)
    {
        if (definition == null && (includeScheme || archivePose.HasValue || rotaryDriver || exactMotion || splitSwissGraph || closedMotion != null || coupledDrives.HasValue)) throw Error("DEFINITION_REQUIRED");
        var parts = new List<XElement>();
        var assets = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        string[] schemeOnly = [];
        ArchiveGraph.Built? primary = null;
        var snapshots = new Dictionary<int, ArchiveSource>();
        long budget = 480L * MiB;
        var guids = new HashSet<Guid>();
        void Insert(XElement graph, Dictionary<string, byte[]> files, double[]? placement)
        {
            if (graph.Name != MechNs + "Mechanism" || Child(graph, "Nodes")?.HasElements != true) throw Error("MECHANISM_GRAPH");
            if (!Guid.TryParse(Child(graph, "GUID")?.Value, out var guid) || !guids.Add(guid)) throw Error("MECHANISM_GUID");
            var copy = new XElement(graph);
            if (placement != null)
            {
                if (placement.Length != 16 || !AssemblyTools.IsRigid(placement)) throw Error("PLACEMENT");
                var frame = BaseFrame(copy, Objects(copy));
                frame.ReplaceWith(Pose(frame.Name, placement));
            }
            int serial = parts.Count + 1;
            var ids = Objects(copy).Keys.Select((id, i) => (id, key: $"m{serial}i{i + 1}")).ToDictionary(p => p.id, p => p.key);
            foreach (var attr in copy.DescendantsAndSelf().Attributes().Where(a => a.Name == References + "Id" || a.Name == References + "Ref"))
                attr.Value = ids[attr.Value];
            if (Child(copy, "Id") is { } id) id.Value = serial.ToString();
            RemapAssets(copy, files, assets, $"m{serial}-",
                serial == 1 && primary != null ? primary.Sources[0] : snapshots.GetValueOrDefault(serial - 1));
            parts.Add(copy);
        }
        if (definition is { } input)
        {
            var built = primary = await ArchiveGraph.Build(input, generateCh, token, includeScheme, archivePose, rotaryDriver, exactMotion, splitSwissGraph, closedMotion, coupledDrives);
            schemeOnly = built.SchemeOnly;
            name ??= Child(built.Root, "Caption")!.Value;
            budget -= built.Assets.Values.Sum(x => (long)x.Length);
            Insert(built.Root, built.Assets, primaryPlacement);
        }
        if (mechanisms is { } list)
        {
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 64) throw Error("MECHANISMS");
            foreach (var item in list.EnumerateArray())
            {
                var obj = KinematicTree.Fields(item, "mechanism", "path", "sha256", "placement");
                var data = await Load(KinematicTree.ReadText(obj["path"], "path"), token, true);
                if (!data.digest.Equals(KinematicTree.ReadText(obj["sha256"], "sha256"), StringComparison.OrdinalIgnoreCase))
                    throw Error("DIGEST_MISMATCH");
                if (data.version != 2) throw Error("ASSEMBLY_REQUIRES_V2");
                if ((budget -= data.files.Values.Sum(x => (long)x.Length)) < 0) throw Error("SIZE");
                double[]? placement = obj["placement"].ValueKind == JsonValueKind.Undefined ? null :
                    obj["placement"].Deserialize<double[]>() ?? throw Error("PLACEMENT");
                if (data.CopySource(0) is { } snapshot) snapshots[parts.Count] = snapshot;
                Insert(data.xml.Root!, data.files, placement);
            }
        }
        if (parts.Count == 0 || string.IsNullOrWhiteSpace(name) || name.Length > 240 || name.Any(char.IsControl) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw Error("ASSEMBLY_INPUT");
        string[] main = parts.Select(TypeName).Where(t => t is "MillingMachine" or "LatheMillingMachine" or "SwissType2FBMachine").ToArray();
        if (main.Length > 1) throw Error("MULTIPLE_MAIN_MACHINES");
        string mode = main.FirstOrDefault() switch
        {
            "MillingMachine" => "MillingMachineBuilding",
            "LatheMillingMachine" => "LatheMillingMachineBuilding",
            "SwissType2FBMachine" => "SwissTypeMachineBuilding",
            _ => "RobotCellBuilding"
        };
        var root = NewAssembly(name, mode, parts);
        if (definition is { } source)
        {
            schemeOnly = ApplyArchiveSettings(root, source, schemeOnly);
            if (!archivePose.HasValue && !exactMotion && closedMotion == null)
            {
                schemeOnly = ApplyArchiveChannels(root, source, schemeOnly, includeScheme || splitSwissGraph);
                schemeOnly = ApplyArchiveMotion(root, primary!.Scheme!, source, schemeOnly);
            }
            schemeOnly = ApplyArchiveDecorations(root, primary!.Scheme!, source, schemeOnly);
            snapshots[0] = primary.Sources[0];
            snapshots[0].SchemeOnly = schemeOnly;
        }
        return WriteNew(new(root, assets, schemeOnly) { Sources = snapshots }, false, token);
    }

    private static XElement NewAssembly(string name, string mode, List<XElement> parts)
    {
        XNamespace a = AssemblyNs, s = SettingsNs;
        string guid = Guid.NewGuid().ToString();
        XElement Direction(string key, int x, int y, int z) => new(s + key, new XElement(Unity + "x", x), new XElement(Unity + "y", y), new XElement(Unity + "z", z));
        var settings = new XElement(a + "AssemblySettings", new XAttribute(References + "Id", "settings"),
            new XElement(s + "AnglesInDegrees", true), new XElement(s + "AssemblyDeveloper", "MachineMakerMcp"),
            new XElement(s + "CirclesDivision", "Halves"), new XElement(s + "Coolants"),
            new XElement(s + "GougeDetectionTolerance", new XElement(s + "Value", .5), new XElement(s + "m_Units", "MilliMeter")),
            new XElement(s + "IsToolTipCompensated", true), new XElement(s + "MaxArcRadius", 1000),
            new XElement(s + "MinArcLength", 3), new XElement(s + "MinDistance", .5), new XElement(s + "OPIncStep", 1),
            new XElement(s + "OPInitialNum", 54), new XElement(s + "OPPrefix", "G"), new XElement(s + "ReorientationMode", "rmPath"),
            new XElement(s + "SimulationResolution", "srHigh"), new XElement(s + "SnapBaseToPositioner", true),
            new XElement(s + "SpatialArcs", true), new XElement(s + "ToolChangeOutputMode", "Machine"),
            new XElement(s + "UseArc", true), new XElement(s + "UseArcsInXYPlane", true));
        return new XElement(a + "AssemblyData", new XAttribute(XNamespace.Xmlns + "z", References),
            new XAttribute(XNamespace.Xmlns + "i", Instance), new XAttribute(References + "Id", "assembly"),
            new XElement(a + "ApproachLeadList"), settings, new XElement(a + "AssemblyVersion", 1),
            new XElement(a + "CollidedMeshes"), new XElement(a + "DataVersion", 0), new XElement(a + "DefaultName", name),
            new XElement(a + "DrawingDimensions"), Pose(a + "FloorCS", ArchiveGraph.Identity()), new XElement(a + "FloorCSToolActivated", false),
            new XElement(a + "GizmoDirections", Direction("FrontDirection", 0, 1, 0), Direction("RightDirection", 1, 0, 0), Direction("UpDirection", 0, 0, 1)),
            new XElement(a + "Guid", guid), new XElement(a + "HeavyAxes", ""), new XElement(a + "Id", guid),
            new XElement(a + "IgnoreCollisionDataList"), new XElement(a + "IsNameChanged", true),
            new XElement(a + "LeadsEditedManually", false), new XElement(a + "Mechanisms", parts), new XElement(a + "Mode", mode),
            new XElement(a + "Name", name), new XElement(a + "PreviewPictureFileName", PreviewEntry),
            new XElement(a + "ReturnLeadList"), new XElement(a + "State", "ProjectLoaded"),
            new XElement(a + "SubMachines"), new XElement(a + "XMLFileName", ""));
    }
}
