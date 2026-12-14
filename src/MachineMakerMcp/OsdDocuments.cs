using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "transform_osd", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Повернуть и перенести изображение OSD в новой копии, включая линии и Snap. " +
        "deltaRowMajor — жёсткая матрица 4×4 по строкам для столбца. Она действует слева на текущее " +
        "размещение файла. Перенос в единицах OSD. Схема станка не меняется.")]
    public static Task<string> Transform(string path, string sourceSha256, double[] deltaRowMajor,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        var source = await Snapshot(path, sourceSha256, cancellationToken);
        var result = OsdRigid.Apply(source, deltaRowMajor, cancellationToken, out var info);
        return Result(result, info, "transform", cancellationToken, sourceSha256, info.snapCount);
    });

    [McpServerTool(Name = "export_osd_to_sc", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Записать один сеточный документ SolidCraft (.sc) прямо из OSD. " +
        "Требуется подтверждение units=mm. Matrix применяется к вершинам один раз. " +
        "Без плагинов и запуска CAD. Сохраните исходный OSD для восстановления цвета, линий и Snap.")]
    public static Task<string> ExportToSc(string path, string sourceSha256, string units,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        if (units != "mm") throw new McpException("OSD_UNITS_REQUIRED");
        byte[] source = await Snapshot(path, sourceSha256, cancellationToken);
        var original = OsdExchange.Read(source, cancellationToken, out _);
        var mesh = OsdMesh.Decode(source, true, cancellationToken);
        if (mesh.Triangles.Length == 0) throw new McpException("OSD_NO_SURFACE");
        byte[] document = OsdScContainer.Encode(mesh, cancellationToken);
        var roundTrip = OsdScContainer.Decode(document, cancellationToken);
        if (!SameSurface(mesh, roundTrip, cancellationToken))
            throw new McpException("SC_MESH_READBACK_FAILED");
        return new
        {
            schema = "mm.osd-sc/1", sourceSha256, sha256 = Hash(document),
            path = Publish("component.sc", document, cancellationToken),
            vertexCount = mesh.Vertices.Length, triangleCount = mesh.Triangles.Length,
            original.snapCount, original.matrixRowMajor, frame = "osd-placed", units,
            surfaceOnly = true, matrixApplied = true, camVerified = false
        };
    });

    [McpServerTool(Name = "import_sc_to_osd", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Прочитать один mesh_import из .sc SolidCraft 91 без CAD. " +
        "Если заданы originalPath и originalSha256 и все вершины треугольников совпали по порядку, " +
        "сохранить исходный OSD побайтно. Иначе записать новую поверхность с единичной Matrix без Snap. " +
        "Для известного поворота и переноса задайте также deltaRowMajor (4×4 по строкам, слева, мм). " +
        "Тогда допускается только точное совпадение после преобразования, без пересборки при расхождении.")]
    public static Task<string> ImportSc(string path, string sourceSha256,
        string? originalPath = null, string? originalSha256 = null, string? signature = null,
        double[]? color = null, double[]? deltaRowMajor = null, CancellationToken cancellationToken = default) =>
        Run(cancellationToken, async () =>
        {
            if ((originalPath == null) != (originalSha256 == null) || (deltaRowMajor != null && originalPath == null))
                throw new McpException("OSD_ORIGINAL_PAIR");
            if (deltaRowMajor != null && (color != null || signature != null))
                throw new McpException("OSD_PRESERVE_STYLE_CONFLICT");
            var document = await Snapshot(path, sourceSha256, cancellationToken, ".sc", limit: 12 * 1024 * 1024);
            var mesh = OsdScContainer.Decode(document, cancellationToken);
            int? snaps = null;
            if (originalPath != null)
            {
                var data = await Snapshot(originalPath, originalSha256, cancellationToken);
                if (deltaRowMajor != null)
                {
                    var transformed = RestoreTransformed(data, mesh, deltaRowMajor, cancellationToken, out var info);
                    return Result(transformed, info, "preserve-transformed", cancellationToken, sourceSha256, info.snapCount);
                }
                var original = OsdExchange.Read(data, cancellationToken, out _);
                if (original.surfaceVertices == 0) throw new McpException("OSD_NO_SURFACE");
                snaps = original.snapCount;
                if (SameSurface(OsdMesh.Decode(data, true, cancellationToken), mesh, cancellationToken))
                {
                    if (color != null || signature != null)
                        throw new McpException("OSD_PRESERVE_STYLE_CONFLICT");
                    return Result(data, "preserve-original", cancellationToken, sourceSha256, snaps);
                }
            }
            var encoded = OsdMeshWriter.Encode(mesh, Identity, signature ?? "The CAM", color ?? Gray, cancellationToken);
            return Result(encoded, "import-sc", cancellationToken, sourceSha256, snaps, rebuilt: true);
        });

    // Validate the actual matrix that will be read back from the new OSD, avoiding a second
    // application of the original placement to the already placed SC vertices.
    internal static byte[] RestoreTransformed(byte[] source, OsdMesh document, double[] delta, CancellationToken token,
        out OsdExchange.Summary info)
    {
        var candidate = OsdRigid.Apply(source, delta, token, out info);
        if (info.surfaceVertices == 0) throw new McpException("OSD_NO_SURFACE");
        var placed = OsdMesh.Decode(candidate, true, token);
        if (!SameSurface(placed, document, token))
            throw new McpException("OSD_TRANSFORM_MISMATCH");

        // An unreferenced SC vertex would otherwise silently disappear on return.
        var used = new bool[document.Vertices.Length];
        foreach (var face in document.Triangles)
        {
            token.ThrowIfCancellationRequested();
            foreach (int index in face) used[index] = true;
        }
        if (used.AsSpan().Contains(false)) throw new McpException("OSD_TRANSFORM_MISMATCH");
        return candidate;
    }

    // A changed triangle order is inconclusive. Only exact, ordered positions permit byte reuse.
    internal static bool SameSurface(OsdMesh a, OsdMesh b, CancellationToken token)
    {
        if (a.Triangles.Length != b.Triangles.Length || a.Triangles.Length == 0) return false;
        for (int i = 0; i < a.Triangles.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            for (int k = 0; k < 3; k++)
                if (!a.Vertices[a.Triangles[i][k]].AsSpan().SequenceEqual(b.Vertices[b.Triangles[i][k]]))
                    return false;
        }
        return true;
    }
}
