using System.ComponentModel;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private sealed record ImportCommand(ImportNode STGeomRoot, ImportFrame?[]? CoordinateSystems);
    private sealed record ImportNode(string? Name, string? Model, ImportNode?[]? Items);
    private sealed record ImportFrame(string? Name, bool IsBaseCS, double[]? Matrix);

    private static readonly JsonSerializerOptions ImportJson = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowDuplicateProperties = false
    };

    [McpServerTool(Name = "import_geometries_manifest", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Прочитать штатный JSON ImportGeometries. Скопировать OSD в пакет mm.assembly/1, " +
        "сохранить CoordinateSystems в отдельном JSON. Пути Model ограничены dataDirectory, по умолчанию каталогом команды. applyCoordinateSystemIndex выбирает систему по индексу с нуля и переносит в неё копии.")]
    public static Task<string> ImportGeometriesManifest(string path, string? sourceSha256 = null,
        string? dataDirectory = null, int? applyCoordinateSystemIndex = null,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        string local = LocalSnapshot.LocalPath(path, "IMPORT_GEOMETRIES_PATH");
        string dataRoot = dataDirectory == null ? Path.GetDirectoryName(local)! :
            LocalSnapshot.LocalPath(dataDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                "IMPORT_GEOMETRIES_DATA_DIRECTORY");
        if (!Directory.Exists(dataRoot)) throw new McpException("IMPORT_GEOMETRIES_DATA_DIRECTORY");
        var commandBytes = await LocalSnapshot.Read(local, "IMPORT_GEOMETRIES", cancellationToken);
        var digest = Hash(commandBytes);
        if (sourceSha256 != null && digest != sourceSha256)
            throw new McpException("IMPORT_GEOMETRIES_DIGEST");
        ImportCommand command;
        try
        {
            int bom = commandBytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            command = JsonSerializer.Deserialize<ImportCommand>(commandBytes.AsSpan(bom), ImportJson)
                ?? throw new JsonException();
        }
        catch (JsonException) { throw new McpException("IMPORT_GEOMETRIES_FORMAT"); }
        if (command.STGeomRoot is null) throw new McpException("IMPORT_GEOMETRIES_ROOT");

        var frames = (command.CoordinateSystems ?? []).Select(frame =>
        {
            if (frame is null || frame.Matrix is { Length: not (0 or 16) } ||
                frame.Matrix is { } matrix && !matrix.All(double.IsFinite))
                throw new McpException("IMPORT_GEOMETRIES_FRAME");
            return new
            {
                frame.Name, frame.IsBaseCS, sourceMatrix = frame.Matrix,
                matrixRowMajor = frame.Matrix is { Length: 16 } ? frame.Matrix : Identity
            };
        }).ToArray();

        int baseIndex = Array.FindIndex(frames, frame => frame.IsBaseCS);
        double[]? placement = null;
        if (applyCoordinateSystemIndex is int selected)
        {
            if (selected < 0 || selected >= frames.Length || !AssemblyTools.IsRigid(frames[selected].matrixRowMajor))
                throw new McpException("IMPORT_GEOMETRIES_FRAME_SELECTION");
            placement = MillingGeometryKinematics.Inverse(frames[selected].matrixRowMajor);
            if (!AssemblyTools.IsRigid(placement)) throw new McpException("IMPORT_GEOMETRIES_FRAME_SELECTION");
        }
        var exportedFrames = frames.Select((frame, index) =>
        {
            var result = placement == null ? frame.matrixRowMajor :
                KinematicPoses.Multiply(placement, frame.matrixRowMajor);
            if (!result.All(double.IsFinite)) throw new McpException("IMPORT_GEOMETRIES_FRAME");
            return new
            {
                index, frame.Name, frame.IsBaseCS, frame.sourceMatrix, frame.matrixRowMajor,
                resultMatrixRowMajor = result
            };
        }).ToArray();

        var modelFrames = new List<object>();
        var nodes = new List<AssemblyTools.Node>();
        var assets = new List<AssemblyTools.Asset>();
        var copies = new Dictionary<string, AssemblyTools.Asset>(StringComparer.Ordinal);
        var pending = new Stack<(ImportNode Node, string Id, string? Parent)>();
        pending.Push((command.STGeomRoot, "", null));
        var output = StepImageDirectory.Create(facets: true);
        try
        {
            long size = 0;
            while (pending.TryPop(out var entry))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (nodes.Count >= 4096) throw new McpException("IMPORT_GEOMETRIES_SIZE");
                string? model = null;
                if (!string.IsNullOrEmpty(entry.Node.Model))
                {
                    string source = ResolveImportModel(dataRoot, entry.Node.Model);
                    if (!copies.TryGetValue(source, out var asset))
                    {
                        if (copies.Count >= 512) throw new McpException("IMPORT_GEOMETRIES_SIZE");
                        var bytes = await Snapshot(source, null, cancellationToken, optional: true, limit: StepWorker.ImageLimit);
                        size += bytes.Length;
                        if (size > 512L * 1024 * 1024) throw new McpException("IMPORT_GEOMETRIES_SIZE");
                        var summary = OsdExchange.Read(bytes, cancellationToken, out _);
                        var result = summary;
                        if (placement != null)
                            bytes = OsdRigid.Apply(bytes, placement, cancellationToken, out result);
                        asset = new($"model-{assets.Count:D4}.osd", result.sha256, "not_requested");
                        output.Write(asset.Path, bytes, result.sha256);
                        copies.Add(source, asset);
                        modelFrames.Add(new
                        {
                            model = asset.Path, sourceSha256 = summary.sha256, resultSha256 = result.sha256,
                            sourceMatrixRowMajor = summary.matrixRowMajor, resultMatrixRowMajor = result.matrixRowMajor
                        });
                        assets.Add(asset);
                    }
                    model = asset.Path;
                }
                nodes.Add(new(entry.Id, entry.Parent, entry.Node.Name, model));
                var children = entry.Node.Items ?? [];
                for (int i = children.Length - 1; i >= 0; i--)
                    if (children[i] is { } child)
                        pending.Push((child, $"{entry.Id}/Items/{i}", entry.Id));
            }

            var manifest = new AssemblyTools.Manifest("mm.assembly/1", "unknown", nodes.ToArray(), assets.ToArray(), []);
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonSerializerOptions.Web);
            if (manifestBytes.Length > 4 * 1024 * 1024) throw new McpException("IMPORT_GEOMETRIES_SIZE");
            AssemblyTools.ValidateGeneratedManifest(manifestBytes);
            var coordinateBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = "mm.import-geometries-coordinate-systems/1", sourceSha256 = digest, baseCoordinateSystemIndex = baseIndex < 0 ? (int?)null : baseIndex,
                applyCoordinateSystemIndex, sourceToResultRowMajor = placement ?? Identity,
                coordinateSystems = exportedFrames, models = modelFrames
            }, JsonSerializerOptions.Web);
            const string manifestName = "assembly.mm.json", coordinateName = "coordinate-systems.json";
            string manifestSha256 = Hash(manifestBytes), coordinateSystemsSha256 = Hash(coordinateBytes);
            output.Write(manifestName, manifestBytes, manifestSha256);
            output.Write(coordinateName, coordinateBytes, coordinateSystemsSha256);
            cancellationToken.ThrowIfCancellationRequested();
            return new
            {
                schema = "mm.import-geometries/1", sourceSha256 = digest,
                manifestPath = Path.Combine(output.Path, manifestName), manifestSha256,
                coordinateSystemsPath = Path.Combine(output.Path, coordinateName), coordinateSystemsSha256,
                nodeCount = nodes.Count, modelCount = assets.Count, applyCoordinateSystemIndex
            };
        }
        catch { output.Cleanup(); throw; }
    });

    private static string ResolveImportModel(string dataRoot, string model)
    {
        if (!Path.IsPathFullyQualified(model) && Path.IsPathRooted(model))
            throw new McpException("IMPORT_GEOMETRIES_MODEL");
        string path = Path.IsPathFullyQualified(model) ? model : Path.Combine(dataRoot, model);
        var parts = LocalSnapshot.PathParts(path, "IMPORT_GEOMETRIES_MODEL");
        string canonical = char.ToUpperInvariant(path[0]) + ":" + Path.DirectorySeparatorChar +
            string.Join(Path.DirectorySeparatorChar, parts);
        string root = char.ToUpperInvariant(dataRoot[0]) + dataRoot[1..];
        if (!canonical.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new McpException("IMPORT_GEOMETRIES_MODEL");
        return canonical;
    }
}
