using System.Buffers.Binary;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static partial class OsdTools
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly double[] Identity = [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1];
    private static readonly double[] Gray = [0.6, 0.6, 0.6];
    private const int FileLimit = StepWorker.ImageLimit;
    internal static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    internal static async Task<byte[]> Snapshot(string path, string? digest, CancellationToken token,
        string extension = ".osd", bool optional = false, int limit = FileLimit)
    {
        token.ThrowIfCancellationRequested();
        if ((!optional || digest != null) &&
            (digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigitLower)))
            throw new McpException("OSD_DIGEST_FORMAT");
        if (string.IsNullOrEmpty(path) || !path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            throw new McpException("OSD_PATH");
        var local = LocalSnapshot.LocalPath(path, "OSD_PATH");
        var data = await LocalSnapshot.Read(local, "OSD", token, limit);
        if (digest != null && Hash(data) != digest) throw new McpException("OSD_DIGEST_MISMATCH");
        return data;
    }

    private static async Task<string> Run(CancellationToken token, Func<Task<object>> action)
    {
        await Gate.WaitAsync(token);
        try { return JsonSerializer.Serialize(await action(), JsonSerializerOptions.Web); }
        catch (InvalidDataException) { throw new McpException("OSD_INVALID"); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        { throw new McpException("OSD_NOT_FOUND"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new McpException("OSD_IO_FAILED"); }
        finally { Gate.Release(); }
    }

    // Independent output directories survive EOF so a caller can use the result in another session.
    private static string Publish(string name, byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory = StepImageDirectory.Create(facets: true);
        try
        {
            directory.Write(name, bytes, Hash(bytes));
            token.ThrowIfCancellationRequested();
            return Path.Combine(directory.Path, name);
        }
        catch { directory.Cleanup(); throw; }
    }

    private static object Result(byte[] data, string action, CancellationToken token,
        string? sourceSha256 = null, int? previousSnaps = null, bool rebuilt = false)
    {
        return Result(data, OsdExchange.Read(data, token, out _), action, token, sourceSha256, previousSnaps, rebuilt);
    }

    private static object Result(byte[] data, OsdExchange.Summary summary, string action, CancellationToken token,
        string? sourceSha256, int? previousSnaps, bool rebuilt = false)
    {
        return new
        {
            schema = "mm.osd-result/1", action, path = Publish("model.osd", data, token),
            sourceSha256, summary.sha256, summary.payloadSha256, summary.metadataOnly,
            summary.matrixRowMajor, summary.min, summary.max, summary.surfaceVertices,
            summary.snapCount, previousSnaps, rebuilt, requiresReview = rebuilt,
            frame = "osd-placed", camVerified = false, motionChecked = false, chChecked = false
        };
    }

    [McpServerTool(Name = "inspect_osd_mesh", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Прочитать OSD 2.00 без MachineMaker. Границы, SHA-256, Matrix, Snap, число треугольников. " +
        "Для получения сетки укажите triangleCount от 1 до 1024. Индексы с нуля внутри страницы. " +
        "При placed=true матрица файла уже учтена. В следующих запросах передайте полученный sourceSha256.")]
    public static Task<string> InspectMesh(string path, string? sourceSha256 = null,
        bool placed = false, int firstTriangle = 0, int triangleCount = 0, CancellationToken cancellationToken = default) =>
        Run(cancellationToken, async () =>
        {
            var bytes = await Snapshot(path, sourceSha256, cancellationToken, optional: true);
            var info = OsdExchange.Read(bytes, cancellationToken, out _);
            var mesh = OsdMesh.Decode(bytes, placed, cancellationToken);
            if (firstTriangle < 0 || firstTriangle > mesh.Triangles.Length || triangleCount is < 0 or > 1024)
                throw new McpException("OSD_PAGE_RANGE");
            int end = Math.Min(firstTriangle + triangleCount, mesh.Triangles.Length);
            var vertices = new List<double[]>();
            var indexes = new Dictionary<int, int>();
            int Index(int id)
            {
                if (!indexes.TryGetValue(id, out int index))
                {
                    indexes.Add(id, index = vertices.Count);
                    vertices.Add(mesh.Vertices[id]);
                }
                return index;
            }
            var triangles = new int[end - firstTriangle][];
            for (int i = firstTriangle; i < end; i++)
                triangles[i - firstTriangle] = Array.ConvertAll(mesh.Triangles[i], Index);
            return new
            {
                schema = "mm.osd-mesh/1", sourceSha256 = info.sha256, info.payloadSha256,
                info.metadataOnly, info.matrixRowMajor, info.snapCount, info.surfaceVertices,
                frame = placed ? "osd-placed" : "osd-local", units = "unknown",
                placedMin = info.min, placedMax = info.max,
                vertexCount = mesh.Vertices.Length, triangleCount = mesh.Triangles.Length,
                firstTriangle, vertices, triangles, nextTriangle = end < mesh.Triangles.Length ? (int?)end : null
            };
        });

    [McpServerTool(Name = "create_osd_mesh", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Создать новый OSD 2.00 из локальных вершин XYZ и треугольников с индексами от 0. " +
        "До 100000 граней, матрица по строкам для столбца, цвет RGB 0..1. Подпись The CAM или SprutCAM.")]
    public static Task<string> CreateMesh(double[][] vertices, int[][] triangles, double[]? matrixRowMajor = null,
        double[]? color = null, string signature = "The CAM", CancellationToken cancellationToken = default) =>
        Run(cancellationToken, () =>
        {
            var data = OsdMeshWriter.Encode(new OsdMesh(vertices, triangles), matrixRowMajor ?? Identity,
                signature, color ?? Gray, cancellationToken);
            return Task.FromResult(Result(data, "create", cancellationToken));
        });

    [McpServerTool(Name = "translate_osd", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Сместить изображение на delta=[dx,dy,dz] в выходных координатах OSD. " +
        "Только три числа в Matrix новой копии, без изменения геометрии, Snap, XML и осей.")]
    public static Task<string> Translate(string path, string sourceSha256, double[] delta,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        if (delta is not { Length: 3 } || !delta.All(double.IsFinite)) throw new McpException("OSD_DELTA");
        byte[] bytes = await Snapshot(path, sourceSha256, cancellationToken);
        var original = OsdExchange.Read(bytes, cancellationToken, out int start);
        for (int i = 0; i < 3; i++)
        {
            if (delta[i] == 0) continue;
            double prior = original.matrixRowMajor[4 * i + 3], value = prior + delta[i];
            if (!double.IsFinite(value) || value == prior || Math.Abs((value - prior) - delta[i]) > 0.001)
                throw new McpException("OSD_DELTA_PRECISION");
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(start + 1 + (12 + i) * 8), value);
        }
        return Result(bytes, "translate", cancellationToken, sourceSha256, original.snapCount);
    });

    [McpServerTool(Name = "trim_osd", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Срез замкнутой сетки по локальной оси x, y или z. Оставить координаты >= minimum. " +
        "Один выпуклый контур без вершин на плоскости. Новая копия сохраняет Matrix, пересоздаёт цвет и линии, теряет Snap.")]
    public static Task<string> Trim(string path, string sourceSha256, string axis, double minimum,
        double[]? color = null, CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        byte[] bytes = await Snapshot(path, sourceSha256, cancellationToken);
        var original = OsdExchange.Read(bytes, cancellationToken, out _);
        var mesh = OsdMesh.Decode(bytes, false, cancellationToken);
        var cut = OsdTrim.Cut(mesh, axis, minimum, cancellationToken);
        var output = OsdMeshWriter.Encode(cut, original.matrixRowMajor,
            bytes.AsSpan().StartsWith("+SprutCAM"u8) ? "SprutCAM" : "The CAM", color ?? Gray, cancellationToken);
        return Result(output, "trim", cancellationToken, sourceSha256, original.snapCount, rebuilt: true);
    });
}
