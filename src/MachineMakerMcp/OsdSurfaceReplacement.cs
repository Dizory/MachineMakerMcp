using System.Buffers.Binary;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    public sealed record SurfaceColorOverride(int? TriangleIndex, double[]? Rgb);

    [McpServerTool(Name = "replace_osd_surface", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Заменить поверхность OSD сеткой из .sc, .osd или фасетного .step/.stp. Matrix, линии и Snap остаются в системе исходника. " +
        "frame задаёт систему входной сетки: osd-local или osd-placed. deltaRowMajor задаёт общее жёсткое преобразование OSD. " +
        "Сетка osd-placed задаётся в итоговых координатах после deltaRowMajor. Для .sc и STEP подтвердите units=mm. Для STEP с несколькими телами задайте stepPartIndex с нуля. " +
        "Цвета исходника переносятся автоматически. Для нескольких цветов используется геометрическое соответствие с colorToleranceMm (по умолчанию 0.001 мм). " +
        "При однозначном покрытии новый треугольник может быть разрезан по границам цветов. Для ручного назначения используйте triangleColors для всей сетки или colorOverrides с элементами {triangleIndex,rgb} для отдельных входных треугольников.")]
    public static Task<string> ReplaceSurface(string path, string sourceSha256, string replacementPath,
        string replacementSha256, string frame, string? units = null, double[][]? triangleColors = null,
        int? stepPartIndex = null,
        CancellationToken cancellationToken = default, double? colorToleranceMm = null,
        SurfaceColorOverride?[]? colorOverrides = null, double[]? deltaRowMajor = null) => Run(cancellationToken, async () =>
    {
        if (frame is not ("osd-local" or "osd-placed")) throw new McpException("OSD_REPLACEMENT_FRAME");
        if (triangleColors != null && colorOverrides != null)
            throw new McpException("OSD_SURFACE_COLOR_OVERRIDES: Specify either triangleColors or colorOverrides.");
        double colorTolerance = colorToleranceMm ?? OsdSurfaceColors.DefaultToleranceMm;
        if (!(colorTolerance > 0) || !double.IsFinite(colorTolerance * colorTolerance))
            throw new McpException("OSD_SURFACE_COLOR_TOLERANCE: Specify a positive finite tolerance in millimeters.");
        byte[] source = await Snapshot(path, sourceSha256, cancellationToken);
        if (deltaRowMajor != null) source = OsdRigid.Apply(source, deltaRowMajor, cancellationToken);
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
            {
                ReadColorOverrides(colorOverrides, 0, cancellationToken);
                return WithOverrideCount(Result(source, original, "preserve-empty", cancellationToken,
                    sourceSha256, original.snapCount), 0);
            }
        }
        var overrides = ReadColorOverrides(colorOverrides, mesh.Triangles.Length, cancellationToken);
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
        byte[] result = ReplaceSurfaceRecords(source, matrixOffset, original, mesh, triangleColors, overrides,
            colorTolerance, cancellationToken);
        return WithOverrideCount(Result(result, "replace-surface", cancellationToken,
            sourceSha256, original.snapCount, rebuilt: true), overrides.Count);
    });

    private static byte[] ReplaceSurfaceRecords(byte[] source, int matrixOffset, OsdExchange.Summary original,
        OsdMesh mesh, double[][]? triangleColors, IReadOnlyDictionary<int, double[]> overrides,
        double colorTolerance, CancellationToken token)
    {
        int start = MachineTools.NextRecord(source, matrixOffset);
        using var output = new MemoryStream();
        using var retained = new MemoryStream();
        var bounds = new OsdExchange.SurfaceBounds(Identity);
        int mode = 0;
        int colorOffset = -1;
        int firstSurfaceColor = -1;
        bool mixed = false;
        bool usesDefaultWireColor = false;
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
                if (firstSurfaceColor < 0 || colorOffset < 0 || !SameColor(source, colorOffset, firstSurfaceColor))
                    mixed = true;
            }
            // Drop old facet normals along with their vertices. Preserve color state for later wire records.
            if (op != 5 && (mode < 4 || op is not (0 or 1 or 2 or 3)))
                retained.Write(source.AsSpan(i, end - i));
            if (op == 3 && mode is >= 1 and <= 3)
            {
                usesDefaultWireColor |= colorOffset < 0;
                AddBounds(source.AsSpan(i + 1), bounds);
            }
            if (op == 1) mode = 0;
            i = end;
        }

        double[] rgb = Gray;
        if (triangleColors == null)
        {
            if (overrides.Count == mesh.Triangles.Length)
            {
                triangleColors = Enumerable.Range(0, mesh.Triangles.Length).Select(i => overrides[i]).ToArray();
            }
            else if (firstSurfaceColor < 0)
            {
                if (overrides.Count == 0) throw new McpException("OSD_SURFACE_COLORS_REQUIRED");
                int missing = Enumerable.Range(0, mesh.Triangles.Length).First(i => !overrides.ContainsKey(i));
                throw OsdSurfaceColors.Failure("UNMATCHED", missing);
            }
            else if (mixed)
            {
                var originalMesh = OsdMesh.Decode(source, placed: false, token);
                if (overrides.Count == 0 && SameSurface(originalMesh, mesh, token))
                    return source;
                (mesh, triangleColors) = OsdSurfaceColors.Transfer(source, start, mesh, colorTolerance, token, overrides, originalMesh);
            }
            else
            {
                rgb = [ReadCoordinate(source.AsSpan(firstSurfaceColor + 1)), ReadCoordinate(source.AsSpan(firstSurfaceColor + 5)),
                    ReadCoordinate(source.AsSpan(firstSurfaceColor + 9))];
                if (overrides.Count != 0)
                    triangleColors = Enumerable.Range(0, mesh.Triangles.Length)
                        .Select(i => overrides.TryGetValue(i, out var manual) ? manual : rgb).ToArray();
            }
        }
        byte[] encoded = OsdMeshWriter.Encode(mesh, original.matrixRowMajor, "The CAM", rgb, token, triangleColors, writeWire: false);
        OsdExchange.Read(encoded, token, out int replacementMatrix);
        // The replacement contains only a surface. Bounds also include the original wire.
        int surface = MachineTools.NextRecord(encoded, replacementMatrix);
        int next = surface;
        while (next < encoded.Length)
        {
            token.ThrowIfCancellationRequested();
            if (encoded[next] == 3) AddBounds(encoded.AsSpan(next + 1), bounds);
            next = MachineTools.NextRecord(encoded, next);
        }
        output.Write(source.AsSpan(0, start));
        output.Write(encoded.AsSpan(surface));
        if (usesDefaultWireColor)
        {
            Span<byte> defaultColor = stackalloc byte[13];
            defaultColor[0] = 4;
            for (int i = 0; i < 3; i++)
                BinaryPrimitives.WriteSingleLittleEndian(defaultColor[(1 + i * 4)..], (float)Gray[i]);
            output.Write(defaultColor);
        }
        retained.WriteTo(output);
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

    private static Dictionary<int, double[]> ReadColorOverrides(SurfaceColorOverride?[]? entries, int triangles,
        CancellationToken token)
    {
        var overrides = new Dictionary<int, double[]>();
        if (entries == null) return overrides;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry?.TriangleIndex is not int index || (uint)index >= (uint)triangles)
                throw new McpException("OSD_SURFACE_COLOR_OVERRIDES: triangleIndex is outside the input mesh.");
            if (entry.Rgb is not { Length: 3 } rgb || rgb.Any(value => !double.IsFinite(value) || value is < 0 or > 1))
                throw new McpException("OSD_SURFACE_COLOR_OVERRIDES: rgb must contain three finite components between 0 and 1.");
            if (!overrides.TryAdd(index, rgb))
                throw new McpException("OSD_SURFACE_COLOR_OVERRIDES: duplicate triangleIndex.");
        }
        return overrides;
    }

    private static JsonObject WithOverrideCount(object result, int count)
    {
        var json = JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web)!.AsObject();
        json["colorOverridesApplied"] = count;
        return json;
    }

    private static bool SameColor(byte[] data, int first, int second)
    {
        if (first == second) return true;
        for (int component = 1; component <= 9; component += sizeof(float))
            if (ReadCoordinate(data.AsSpan(first + component)) != ReadCoordinate(data.AsSpan(second + component)))
                return false;
        return true;
    }

    private static double ReadCoordinate(ReadOnlySpan<byte> raw) => BinaryPrimitives.ReadSingleLittleEndian(raw);

    private static void AddBounds(ReadOnlySpan<byte> coordinates, OsdExchange.SurfaceBounds bounds) =>
        bounds.Add(ReadCoordinate(coordinates), ReadCoordinate(coordinates[4..]), ReadCoordinate(coordinates[8..]));
}
