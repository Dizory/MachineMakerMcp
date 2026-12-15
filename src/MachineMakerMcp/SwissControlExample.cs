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
        "Передайте previewArguments в preview_swiss_osd_package, imageArguments в create_swiss_osd_images. " +
        "Отдельно для сборки с MachineMaker доступны assemblyArguments для assemble_swiss_osd_package. " +
        "При заданных measurements только сравнить координаты контрольного примера без записи файлов. " +
        "Оба режима работают без запуска CAM.")]
    public static Task<string> PrepareSwissControlExample(CancellationToken cancellationToken = default,
        [Description("Измерения в Base для контрольной головки. Объект с frame=Base, units=mm, manifestSha256 и steps. " +
            "В каждом шаге x1Mm, y1Mm, bDeg и points с тройками F0, F1, F3, R5. " +
            "Порядок (X1, Y1, B) — (0,0,45.25), (25.5,0,45.25), (25.5,32,45.25), (25.5,32,52).")]
        JsonElement? measurements = null, RequestContext<CallToolRequestParams>? context = null) =>
        Run(cancellationToken, () =>
        {
            // The pinned request authenticates the manifest and eight extra models. The manifest pins the four cubes.
            const string requestHash = "b3307c5d7a5c2aab109f18792f3c7cac4406867230623d42dc93a48c1e667fe4";
            const string manifestName = "assembly.mm.json";
            const string error = "SWISS_EXAMPLE_INVALID";
            byte[] Resource(string name, string? sha256)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var stream = typeof(OsdTools).Assembly.GetManifestResourceStream("swiss-control." + name)
                    ?? throw new McpException(error);
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                if (Hash(bytes) != sha256) throw new McpException(error);
                return bytes;
            }

            var assembly = JsonNode.Parse(Resource("assemble.json", requestHash))!.AsObject();
            var manifestSha256 = assembly["manifestSha256"]!.GetValue<string>();
            var input = AssemblyTools.Argument(nameof(measurements), measurements, context);
            if (input.ValueKind != JsonValueKind.Undefined)
            {
                const string referenceHash = "060f6482dbc424eefe6ac4f7f7ba72b5dddec455754ba194e5a7cec36ff79025";
                using var reference = JsonDocument.Parse(Resource("type-a-head-checkpoints.json", referenceHash));
                if (reference.RootElement.GetProperty("manifestSha256").GetString() != manifestSha256)
                    throw new McpException(error);
                return Task.FromResult(SwissHeadMeasurements.Compare(input, reference.RootElement));
            }

            var manifest = Resource("head." + manifestName, manifestSha256);
            var models = AssemblyTools.ParsePinnedManifest(manifest, manifestSha256).Models;
            if (models.Length != 4 || assembly["path"]!.GetValue<string>() != "{{ROOT}}/head/" + manifestName)
                throw new McpException(error);

            var files = new Dictionary<string, byte[]> { [manifestName] = manifest };
            for (int i = 0; i < models.Length; i++)
            {
                string name = $"part-000{i + 1}.osd";
                if (models[i].Path != name) throw new McpException(error);
                files.Add(name, Resource("head." + name, models[i].Sha256));
            }

            // Only fixed leaf names are used on disk. Keep the four manifest-relative paths intact.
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
                assembly["path"] = Path.Combine(output.Path, manifestName);
                foreach (var (row, name) in extra) row["path"] = Path.Combine(output.Path, name);
                var images = assembly.DeepClone().AsObject();
                images.Remove("spindleImages");
                images.Remove("nodeImages");
                images.Remove("expectedAxes");
                var preview = images.DeepClone().AsObject();
                preview.Remove("groupByBranch");
                preview.Remove("rebaseTranslations");
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult<object>(new
                {
                    schema = "mm.swiss-control-example/1", temporary = true, directory = output.Path,
                    source = "https://github.com/Dizory/MachineMaker19-Research/tree/52a126b2edde6417779fe5ba4c432050ce4b295c/contracts/swiss/type-a-control",
                    manifestSha256, previewArguments = preview, imageArguments = images, assemblyArguments = assembly,
                    machineCoreVerified = false, editorVerified = false, camVerified = false,
                    motionChecked = false, chChecked = false
                });
            }
            catch { output.Cleanup(); throw; }
        });
}
