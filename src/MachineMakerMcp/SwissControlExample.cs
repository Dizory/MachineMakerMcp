using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "prepare_swiss_control_example", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Подготовить встроенный пример Swiss Type A с ручной B в новом временном каталоге. " +
        "Для контрольной сборки с CH задайте только splitHead=true и acceptanceSetup=true. " +
        "Передайте previewArguments в preview_swiss_osd_package, imageArguments в create_swiss_osd_images. " +
        "При splitHead=true передайте headImageArguments в create_swiss_osd_images, чтобы получить обе " +
        "модели, положения гнёзд и зазоры при 0°, начальном угле B и 90° без повторов. " +
        "С customHead подготовить запросы для своего пакета двух OSD. Сам пакет проверяется при предпросмотре. " +
        "Отдельно для сборки с MachineMaker доступны assemblyArguments для assemble_swiss_osd_package. " +
        "При заданных measurements только сравнить координаты четырёх кубов без записи файлов. " +
        "Все режимы работают без запуска CAM.")]
    public static Task<string> PrepareSwissControlExample(CancellationToken cancellationToken = default,
        [Description("Измерения в Base для контрольной головки. Объект с frame=Base, units=mm, manifestSha256 и steps. " +
            "В каждом шаге x1Mm, y1Mm, bDeg и points с тройками F0, F1, F3, R5. " +
            "Порядок (X1, Y1, B) — (0,0,45.25), (25.5,0,45.25), (25.5,32,45.25), (25.5,32,52).")]
        JsonElement? measurements = null, RequestContext<CallToolRequestParams>? context = null,
        [Description("Подготовить неподвижную щеку и поворотную часть с гнёздами №7 и №11 вместо четырёх кубов. " +
            "При splitHead=true поле measurements нужно опустить.")]
        bool splitHead = false,
        [Description("Начальный угол ручной B в градусах только для splitHead=true. Число от 0 до 90, " +
            "по умолчанию 45.25. Значение должно точно сохраняться в Single и XML. Подходит шаг 0.0625°.")]
        JsonElement? initialDeg = null,
        [Description("Только при splitHead=true. Подготовить assemblyArguments с шестью контрольными ходами, " +
            "согласованными expectedAxes, generateCh=true и позицией смены инструмента (0, −100, 0) мм. " +
            "Генерация CH начнётся только при отдельном вызове assemble_swiss_osd_package. " +
            "Для контрольной пары X1/Y2 оставьте начальный угол 45,25° и проектный 0°.")]
        bool acceptanceSetup = false,
        [Description("Только при splitHead=true, без initialDeg и measurements. Объект из пяти полей " +
            "path и manifestSha256 пакета create_osd_package в мм, setup с обоими углами B, " +
            "assemblyToX1 и bindings для /Items/0 и /Items/1, одна fixed и одна rotating. " +
            "Восемь остальных моделей остаются контрольными. До предпросмотра headPackageVerified=false. " +
            "При usesDefaultHolderPositions=true уточните координаты гнёзд в setup.holderPositionsMm.")]
        JsonElement? customHead = null) =>
        Run(cancellationToken, () =>
        {
            // Both heads use the same axis specification and eight additional models.
            const string manifestName = "assembly.mm.json";
            const string error = "SWISS_EXAMPLE_INVALID";
            byte[] Resource(string name, string? sha256)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return SwissControlPreset.Resource(name, sha256);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var assembly = SwissControlPreset.Assembly();
            var manifestSha256 = assembly["manifestSha256"]!.GetValue<string>();
            var input = AssemblyTools.Argument(nameof(measurements), measurements, context);
            var angle = AssemblyTools.Argument(nameof(initialDeg), initialDeg, context);
            var head = AssemblyTools.Argument(nameof(customHead), customHead, context);
            bool custom = head.ValueKind != JsonValueKind.Undefined;
            if (custom && (!splitHead || angle.ValueKind != JsonValueKind.Undefined))
                throw new McpException("SWISS_EXAMPLE_MODE_CONFLICT");
            if (!splitHead && (acceptanceSetup || angle.ValueKind != JsonValueKind.Undefined))
                throw new McpException("SWISS_EXAMPLE_MODE_CONFLICT");
            if (input.ValueKind != JsonValueKind.Undefined)
            {
                if (splitHead) throw new McpException("SWISS_EXAMPLE_MODE_CONFLICT");
                const string referenceHash = "060f6482dbc424eefe6ac4f7f7ba72b5dddec455754ba194e5a7cec36ff79025";
                using var reference = JsonDocument.Parse(Resource("type-a-head-checkpoints.json", referenceHash));
                if (reference.RootElement.GetProperty("manifestSha256").GetString() != manifestSha256)
                    throw new McpException(error);
                return Task.FromResult(SwissHeadMeasurements.Compare(input, reference.RootElement));
            }

            var files = new Dictionary<string, byte[]>();
            if (custom)
            {
                assembly = SwissTools.CustomHeadAssembly(head, assembly);
                manifestSha256 = assembly["manifestSha256"]!.GetValue<string>();
            }
            else if (splitHead)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var split = SwissControlPreset.Split(assembly);
                if (angle.ValueKind != JsonValueKind.Undefined)
                {
                    if (angle.ValueKind != JsonValueKind.Number || !angle.TryGetDouble(out double degrees))
                        throw new McpException("SWISS_B_FORMAT");
                    if (degrees is not (>= 0 and <= 90)) throw new McpException("SWISS_B_RANGE");
                    var setup = split["setup"]!;
                    if (!SwissAxisComparison.ExactScalar(angle, degrees) ||
                        !SwissWorker.SupportedAngles(degrees, setup["designDeg"]!.GetValue<double>()))
                        throw new McpException(SwissWorker.PrecisionError);
                    setup["initialDeg"] = degrees;
                    var b = split["expectedAxes"]!.AsArray().Single(row => row!["axis"]!.GetValue<string>() == "B");
                    b!["home"] = degrees;
                }
                assembly = split;
                manifestSha256 = assembly["manifestSha256"]!.GetValue<string>();

                // The pinned manifest covers both generated OSD digests and their order.
                var cheek = SwissSplitHead.Encode(false, cancellationToken);
                var hub = SwissSplitHead.Encode(true, cancellationToken);
                var manifest = PackageManifest("mm", [Hash(cheek), Hash(hub)]);
                if (Hash(manifest) != manifestSha256) throw new McpException(error);
                files.Add(manifestName, manifest);
                files.Add(PackageFile(0), cheek);
                files.Add(PackageFile(1), hub);
            }
            else
            {
                var manifest = Resource("head." + manifestName, manifestSha256);
                var models = AssemblyTools.ParsePinnedManifest(manifest, manifestSha256).Models;
                if (models.Length != 4 || assembly["path"]!.GetValue<string>() != "{{ROOT}}/head/" + manifestName)
                    throw new McpException(error);
                files.Add(manifestName, manifest);
                for (int i = 0; i < models.Length; i++)
                {
                    string name = PackageFile(i);
                    if (models[i].Path != name) throw new McpException(error);
                    files.Add(name, Resource("head." + name, models[i].Sha256));
                }
            }

            // Only fixed leaf names are used on disk. Keep manifest-relative paths intact.
            var extra = new List<(JsonNode Row, string Name)>();
            void LoadImages(string key, string[] roles)
            {
                var rows = assembly[key]!.AsArray();
                if (rows.Count != roles.Length) throw new McpException(error);
                for (int i = 0; i < roles.Length; i++)
                {
                    var row = rows[i]!;
                    var name = roles[i] + ".osd";
                    if (row["path"]!.GetValue<string>() != "{{ROOT}}/models/" + name) throw new McpException(error);
                    files.Add(name, Resource("models." + name, row["sourceSha256"]!.GetValue<string>()));
                    extra.Add((row, name));
                }
            }
            LoadImages("spindleImages", ["C1", "C2"]);
            LoadImages("nodeImages", ["Base", "X2", "Y1", "Y2", "Z1", "Z2"]);

            var output = StepImageDirectory.Create();
            try
            {
                foreach (var (name, bytes) in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    output.Write(name, bytes, Hash(bytes));
                }
                if (!custom) assembly["path"] = Path.Combine(output.Path, manifestName);
                foreach (var (row, name) in extra) row["path"] = Path.Combine(output.Path, name);
                var images = assembly.DeepClone().AsObject();
                images.Remove("spindleImages");
                images.Remove("nodeImages");
                images.Remove("expectedAxes");
                var preview = images.DeepClone().AsObject();
                preview.Remove("groupByBranch");
                preview.Remove("rebaseTranslations");
                if (acceptanceSetup) SwissControlPreset.ApplyAcceptance(assembly);
                cancellationToken.ThrowIfCancellationRequested();
                var result = new
                {
                    schema = "mm.swiss-control-example/1", temporary = true, directory = output.Path,
                    source = custom ? "customHead" : splitHead
                        ? "https://github.com/Dizory/MachineMaker19-Research/blob/53678e8453876195ce80b86b1f90b32c1b3eb3ac/contracts/swiss/type-a-split-head.json"
                        : "https://github.com/Dizory/MachineMaker19-Research/tree/52a126b2edde6417779fe5ba4c432050ce4b295c/contracts/swiss/type-a-control",
                    manifestSha256, previewArguments = preview, imageArguments = images, assemblyArguments = assembly,
                    machineCoreVerified = false, editorVerified = false, camVerified = false,
                    motionChecked = false, chChecked = false
                };
                if (!splitHead) return Task.FromResult<object>(result);

                var response = JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web)!.AsObject();
                if (custom)
                {
                    response["headPackageVerified"] = false;
                    response["usesDefaultHolderPositions"] = !images["setup"]!.AsObject().ContainsKey("holderPositionsMm");
                }
                var headImages = images.DeepClone().AsObject();
                var initial = images["setup"]!["initialDeg"]!.GetValue<double>();
                headImages["swissHeadAnglesDeg"] = JsonSerializer.SerializeToNode(SwissAuditArguments.HeadAngles(initial));
                response["headImageArguments"] = headImages;
                return Task.FromResult<object>(response);
            }
            catch { output.Cleanup(); throw; }
        });
}

// Use the same pinned JSON for preparation and recognition. No model files are needed here.
internal static class SwissControlPreset
{
    internal static JsonObject Assembly() => JsonNode.Parse(Resource("assemble.json",
        "b3307c5d7a5c2aab109f18792f3c7cac4406867230623d42dc93a48c1e667fe4"))!.AsObject();

    internal static JsonObject Split(JsonObject assembly)
    {
        var split = JsonNode.Parse(Resource("type-a-split-head.json",
            "399948765cfbdebe06af52590f09f472fcb557fc815813913f9689d7e09094d2"))!.AsObject();
        foreach (string key in new[] { "expectedAxes", "spindleImages", "nodeImages" })
            split[key] = assembly[key]!.DeepClone();
        return split;
    }

    internal static void ApplyAcceptance(JsonObject assembly)
    {
        var travel = JsonNode.Parse(Resource("type-a-split-travel.json",
            "0ed1a13bee3a58577768c97291c81ab21b1c73c8e56b09d437fc8f8b8c9c74be"))!;
        var limits = travel["linearLimitsMm"]!.AsArray();
        var axes = assembly["expectedAxes"]!.AsArray()
            .ToDictionary(row => row!["role"]!.GetValue<string>(), StringComparer.Ordinal);
        foreach (var range in limits)
        {
            var axis = axes[range!["role"]!.GetValue<string>()]!;
            axis["min"] = range["min"]!.DeepClone();
            axis["max"] = range["max"]!.DeepClone();
        }
        assembly["linearLimitsMm"] = limits.DeepClone();
        assembly["generateCh"] = true;
        assembly["toolChangeMm"] = new JsonObject { ["x1"] = 0, ["z1"] = -100, ["z2"] = 0 };
    }

    internal static byte[] Resource(string name, string? sha256)
    {
        const string error = "SWISS_EXAMPLE_INVALID";
        using var stream = typeof(OsdTools).Assembly.GetManifestResourceStream("swiss-control." + name)
            ?? throw new McpException(error);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (OsdTools.Hash(bytes) != sha256) throw new McpException(error);
        return bytes;
    }
}
