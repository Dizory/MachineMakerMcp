using System.Buffers.Binary;
using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "replace_osd_surface", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Заменить поверхность OSD сеткой из .sc, .osd или фасетного .step/.stp. Matrix, линии и Snap остаются в системе исходника. " +
        "frame задаёт систему входной сетки: osd-local или osd-placed. Для .sc и STEP подтвердите units=mm. Для STEP с несколькими телами задайте stepPartIndex с нуля. " +
        "Цвета исходника переносятся автоматически. Для нескольких цветов используется геометрическое соответствие с colorToleranceMm (по умолчанию 0.001 мм). " +
        "Для близких параллельных граней учитывается площадь перекрытия. Для ручного назначения используйте triangleColors, по одному RGB на треугольник входной сетки.")]
    public static Task<string> ReplaceSurface(string path, string sourceSha256, string replacementPath,
        string replacementSha256, string frame, string? units = null, double[][]? triangleColors = null,
        int? stepPartIndex = null,
        CancellationToken cancellationToken = default, double? colorToleranceMm = null) => Run(cancellationToken, async () =>
    {
        if (frame is not ("osd-local" or "osd-placed")) throw new McpException("OSD_REPLACEMENT_FRAME");
        double colorTolerance = colorToleranceMm ?? OsdSurfaceColors.DefaultToleranceMm;
        if (!(colorTolerance > 0) || !double.IsFinite(colorTolerance * colorTolerance))
            throw new McpException("OSD_SURFACE_COLOR_TOLERANCE: Specify a positive finite tolerance in millimeters.");
        byte[] source = await Snapshot(path, sourceSha256, cancellationToken);
        var original = OsdExchange.Read(source, cancellationToken, out int matrixOffset);
        if (string.IsNullOrEmpty(replacementPath)) throw new McpException("OSD_PATH");
        string extension = Path.GetExtension(replacementPath).ToLowerInvariant();
        bool step = extension is ".step" or ".stp";
        if (!step && stepPartIndex != null) throw new McpException("OSD_STEP_PART");
        if ((step || extension == ".sc") && units != "mm") throw new McpException("OSD_UNITS_REQUIRED");
        OsdMesh mesh;
        if (extension == ".sc")
        {
            byte[] replacement = await Snapshot(replacementPath, replacementSha256, cancellationToken,
                ".sc", limit: 12 * 1024 * 1024);
            mesh = OsdScContainer.Decode(replacement, cancellationToken);
        }
        else if (step)
        {
            byte[] replacement = await Snapshot(replacementPath, replacementSha256, cancellationToken,
                extension, limit: 32 * 1024 * 1024);
            var geometry = StepPart21.ReadFacets(replacement, cancellationToken, polygons: true);
            int index = stepPartIndex ?? (geometry.Parts.Count == 1 ? 0 : -1);
            if ((uint)index >= (uint)geometry.Parts.Count) throw new McpException("OSD_STEP_PART");
            var facets = geometry.Parts[index].Triangles;
            if (facets.Length > OsdMesh.Limit) throw new McpException("OSD_MESH_LIMIT");
            var vertices = new double[facets.Length * 3][];
            var triangles = new int[facets.Length][];
            for (int i = 0; i < facets.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int start = i * 3;
                facets[i].Points.CopyTo(vertices, start);
                triangles[i] = [start, start + 1, start + 2];
            }
            mesh = new OsdMesh(vertices, triangles);
        }
        else
        {
            byte[] replacement = await Snapshot(replacementPath, replacementSha256, cancellationToken);
            mesh = OsdMesh.Decode(replacement, frame == "osd-placed", cancellationToken);
            if (original.metadataOnly && mesh.Triangles.Length == 0 && triangleColors == null &&
                OsdExchange.Read(replacement, cancellationToken, out _).metadataOnly)
                return Result(source, original, "preserve-empty", cancellationToken, sourceSha256, original.snapCount);
        }
        if (mesh.Triangles.Length == 0) throw new McpException("OSD_NO_SURFACE");
        if (frame == "osd-placed")
        {
            if (!AssemblyTools.IsRigid(original.matrixRowMajor))
                throw new McpException("OSD_SOURCE_MATRIX");
            var inverse = MillingGeometryKinematics.Inverse(original.matrixRowMajor);
            var vertices = new double[mesh.Vertices.Length][];
            for (int i = 0; i < vertices.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double[] p = mesh.Vertices[i];
                vertices[i] = new double[3];
                for (int axis = 0; axis < 3; axis++)
                {
                    int r = axis * 4;
                    vertices[i][axis] = inverse[r] * p[0] + inverse[r + 1] * p[1] +
                        inverse[r + 2] * p[2] + inverse[r + 3];
                }
            }
            mesh = new OsdMesh(vertices, mesh.Triangles);
        }
        byte[] result = ReplaceSurfaceRecords(source, matrixOffset, original, mesh, triangleColors, colorTolerance, cancellationToken);
        return Result(result, "replace-surface", cancellationToken, sourceSha256, original.snapCount, rebuilt: true);
    });

    private static byte[] ReplaceSurfaceRecords(byte[] source, int matrixOffset, OsdExchange.Summary original,
        OsdMesh mesh, double[][]? triangleColors, double colorTolerance, CancellationToken token)
    {
        int start = MachineTools.NextRecord(source, matrixOffset);
        using var output = new MemoryStream();
        output.Write(source.AsSpan(0, start));
        var bounds = new OsdExchange.SurfaceBounds(Identity);
        int mode = 0;
        int colorOffset = -1;
        int firstSurfaceColor = -1;
        bool mixed = false;
        for (int i = start; i < source.Length;)
        {
            token.ThrowIfCancellationRequested();
            int end = MachineTools.NextRecord(source, i);
            int op = source[i];
            if (op == 0) mode = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(i + 1));
            if (op == 4) colorOffset = i;
            if (op == 3 && mode >= 4)
            {
                if (firstSurfaceColor < 0 && original.surfaceVertices > 0 && colorOffset >= 0)
                    firstSurfaceColor = colorOffset;
                if (firstSurfaceColor < 0 || colorOffset < 0 || !source.AsSpan(colorOffset, 13).SequenceEqual(
                        source.AsSpan(firstSurfaceColor, 13)))
                    mixed = true;
            }
            // Drop old facet normals along with their vertices. Preserve color state for later wire records.
            if (mode < 4 || op is not (0 or 1 or 2 or 3))
                output.Write(source.AsSpan(i, end - i));
            if (op == 3 && mode is >= 1 and <= 3) AddBounds(source.AsSpan(i + 1), bounds);
            if (op == 1) mode = 0;
            i = end;
        }

        if (triangleColors == null && (mixed || firstSurfaceColor < 0))
        {
            if (firstSurfaceColor < 0) throw new McpException("OSD_SURFACE_COLORS_REQUIRED");
            triangleColors = OsdSurfaceColors.Transfer(source, start, mesh, colorTolerance, token);
        }
        double[] rgb = triangleColors == null
            ? [ReadCoordinate(source.AsSpan(firstSurfaceColor + 1)), ReadCoordinate(source.AsSpan(firstSurfaceColor + 5)),
                ReadCoordinate(source.AsSpan(firstSurfaceColor + 9))]
            : Gray;
        byte[] encoded = OsdMeshWriter.Encode(mesh, original.matrixRowMajor, "The CAM", rgb, token, triangleColors, writeWire: false);
        OsdExchange.Read(encoded, token, out int replacementMatrix);
        // The replacement contains only a surface. Bounds also include the original wire.
        int surface = MachineTools.NextRecord(encoded, replacementMatrix);
        int next = surface;
        while (encoded[next] != 1)
        {
            token.ThrowIfCancellationRequested();
            if (encoded[next] == 3) AddBounds(encoded.AsSpan(next + 1), bounds);
            next = MachineTools.NextRecord(encoded, next);
        }
        output.Write(encoded.AsSpan(surface, next + 1 - surface));
        if (output.Length > FileLimit) throw new McpException("OSD_REPLACEMENT_LIMIT");
        byte[] result = output.ToArray();
        if (matrixOffset != 105)
        {
            var limits = bounds.Limits!;
            for (int index = 0; index < 6; index++)
                BinaryPrimitives.WriteDoubleLittleEndian(result.AsSpan(106 + index * sizeof(double)),
                    limits[index / 3][index % 3]);
        }
        return result;
    }

    private static double ReadCoordinate(ReadOnlySpan<byte> raw) => BinaryPrimitives.ReadSingleLittleEndian(raw);

    private static void AddBounds(ReadOnlySpan<byte> coordinates, OsdExchange.SurfaceBounds bounds) =>
        bounds.Add(ReadCoordinate(coordinates), ReadCoordinate(coordinates[4..]), ReadCoordinate(coordinates[8..]));
}
