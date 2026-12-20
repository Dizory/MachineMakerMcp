using System.Buffers.Binary;
using System.Text.Json;

namespace MachineMakerMcp.Tests;

public class OsdSurfaceReplacementTests
{
    [Fact]
    public async Task ReplacesLegacyWireFirstSurfaceAndPreservesImplicitWireColor()
    {
        double[] pose = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        var mesh = new OsdMesh([[0, 0, 0], [1, 0, 0], [0, 1, 0]], [[0, 1, 2]]);
        byte[] image = OsdMeshWriter.Encode(mesh, pose, "The CAM", [1, 0, 0], default);
        int wireMode = 301;
        while (image[wireMode] != 5) wireMode = MachineTools.NextRecord(image, wireMode);
        byte[] source = [..image[..299], ..image[(wireMode + 2)..], ..image[301..wireMode]];
        var directory = Directory.CreateTempSubdirectory("osd-wire-first-");
        string target = Path.Combine(directory.FullName, "source.osd");
        string? published = null;
        try
        {
            await File.WriteAllBytesAsync(target, source);
            string hash = OsdTools.Hash(source);
            using var response = JsonDocument.Parse(await OsdTools.ReplaceSurface(target, hash,
                target, hash, "osd-local", triangleColors: [[0, 0, 1]]));
            published = response.RootElement.GetProperty("path").GetString()!;
            byte[] result = await File.ReadAllBytesAsync(published);
            Assert.Equal(new byte[] { 5, 1 }, result[299..301]);
            int mode = 0, wireCount = 0;
            float red = 0;
            for (int i = 301; i < result.Length; i = MachineTools.NextRecord(result, i))
            {
                if (result[i] == 4) red = BinaryPrimitives.ReadSingleLittleEndian(result.AsSpan(i + 1));
                if (result[i] == 0) mode = BinaryPrimitives.ReadInt32LittleEndian(result.AsSpan(i + 1));
                if (result[i] == 1) mode = 0;
                if (result[i] == 3 && mode == 1)
                {
                    Assert.Equal(0.6f, red);
                    wireCount++;
                }
            }
            Assert.Equal(6, wireCount);
        }
        finally
        {
            directory.Delete(recursive: true);
            if (published != null) Directory.Delete(Path.GetDirectoryName(published)!, recursive: true);
        }
    }

    [Fact]
    public async Task RigidReplacementPreservesVertexGradientWhenLocalFacetsMatch()
    {
        double[] identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        double[] delta = [0, -1, 0, 10, 1, 0, 0, 20, 0, 0, 1, 30, 0, 0, 0, 1];
        var mesh = new OsdMesh([[0, 0, 0], [1, 0, 0], [0, 1, 0]], [[0, 1, 2]]);
        byte[] source = OsdMeshWriter.Encode(mesh, identity, "The CAM", [1, 0, 0], default, writeWire: false);
        OsdExchange.Read(source, default, out int matrix);
        int secondVertex = MachineTools.NextRecord(source, matrix) + 2 + 5 + 13 + 13 + 13;
        byte[] blue = new byte[13];
        blue[0] = 4;
        BinaryPrimitives.WriteSingleLittleEndian(blue.AsSpan(9), 1);
        source = [..source[..secondVertex], ..blue, ..source[secondVertex..]];

        var directory = Directory.CreateTempSubdirectory("osd-rigid-gradient-");
        string target = Path.Combine(directory.FullName, "source.osd");
        string? published = null;
        try
        {
            await File.WriteAllBytesAsync(target, source);
            string hash = OsdTools.Hash(source);
            using var response = JsonDocument.Parse(await OsdTools.ReplaceSurface(target, hash,
                target, hash, "osd-local", deltaRowMajor: delta));
            published = response.RootElement.GetProperty("path").GetString()!;
            Assert.Equal(OsdRigid.Apply(source, delta, default), await File.ReadAllBytesAsync(published));
        }
        finally
        {
            directory.Delete(recursive: true);
            if (published != null) Directory.Delete(Path.GetDirectoryName(published)!, recursive: true);
        }
    }

    [Fact]
    public async Task ReplacesOppositeDiagonalAtRigidPoseAndCarriesWireAndSnap()
    {
        double[] pose = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        double[] delta = [0, -1, 0, 10, 1, 0, 0, 20, 0, 0, 1, 30, 0, 0, 0, 1];
        double[] red = [1, 0, 0], blue = [0, 0, 1];
        var original = new OsdMesh([[0, 0, 0], [1, 0, 0], [1, 1, 0], [0, 1, 0]], [[0, 1, 2], [0, 2, 3]]);
        byte[] source = OsdMeshWriter.Encode(original, pose, "The CAM", red, default, [red, blue]);
        int wireStart = 299;
        while (source[wireStart] != 5 || source[wireStart + 1] != 0) wireStart = MachineTools.NextRecord(source, wireStart);
        wireStart += 2;
        byte[] snap = new byte[49];
        snap[0] = 8;
        BinaryPrimitives.WriteDoubleLittleEndian(snap.AsSpan(1), 0.5);
        BinaryPrimitives.WriteDoubleLittleEndian(snap.AsSpan(25), 1);
        source = [..source, ..snap];
        byte[] replacement = OsdScContainer.Encode(
            new OsdMesh([[10, 20, 30], [10, 21, 30], [9, 21, 30], [9, 20, 30]], [[0, 1, 3], [1, 2, 3]]), default);
        string directory = Directory.CreateTempSubdirectory("osd-rigid-retessellation-").FullName;
        string? published = null;
        try
        {
            string target = Path.Combine(directory, "source.osd");
            string edit = Path.Combine(directory, "edit.sc");
            await File.WriteAllBytesAsync(target, source);
            await File.WriteAllBytesAsync(edit, replacement);
            using var response = JsonDocument.Parse(await OsdTools.ReplaceSurface(target, OsdTools.Hash(source),
                edit, OsdTools.Hash(replacement), "osd-placed", "mm", deltaRowMajor: delta));
            published = response.RootElement.GetProperty("path").GetString()!;
            byte[] data = await File.ReadAllBytesAsync(published);
            var info = OsdExchange.Read(data, default, out int matrix);
            Assert.Equal(delta, info.matrixRowMajor);
            var placed = OsdMesh.Decode(data, true, default);
            Assert.Equal(4, placed.Triangles.Length);
            Assert.Contains(placed.Vertices, point => point.SequenceEqual(new double[] { 9.5, 20.5, 30 }));
            int wire = MachineTools.NextRecord(data, matrix);
            while (data[wire] != 0 || BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(wire + 1)) != 1)
                wire = MachineTools.NextRecord(data, wire);
            Assert.True(source.AsSpan(wireStart).SequenceEqual(data.AsSpan(wire, source.Length - wireStart)));
            int surface = MachineTools.NextRecord(data, matrix);
            var surfaceColors = new List<(float Red, float Blue)>();
            (float Red, float Blue) color = default;
            for (int i = surface; data[i] != 5 || data[i + 1] != 0; i = MachineTools.NextRecord(data, i))
            {
                if (data[i] == 4)
                    color = (BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(i + 1)),
                        BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(i + 9)));
                if (data[i] == 3) surfaceColors.Add(color);
            }
            Assert.Equal(6, surfaceColors.Count(value => value == (1, 0)));
            Assert.Equal(6, surfaceColors.Count(value => value == (0, 1)));
            using var snaps = JsonDocument.Parse(await OsdTools.InspectSnaps(published, placed: true));
            var geometry = snaps.RootElement.GetProperty("records")[0].GetProperty("geometry");
            Assert.Equal(new double[] { 10, 20.5, 30 }, geometry.GetProperty("position").EnumerateArray().Select(p => p.GetDouble()));
            Assert.Equal(new double[] { 0, 1, 0 }, geometry.GetProperty("normal").EnumerateArray().Select(p => p.GetDouble()));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
            if (published != null) Directory.Delete(Path.GetDirectoryName(published)!, recursive: true);
        }
    }

    [Fact]
    public void ReportsVertexGradientAsAmbiguousForFlatColorTransfer()
    {
        double[] identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        var mesh = new OsdMesh([[0, 0, 0], [1, 0, 0], [0, 1, 0]], [[0, 1, 2]]);
        byte[] source = OsdMeshWriter.Encode(mesh, identity, "The CAM", [1, 0, 0], default, writeWire: false);
        OsdExchange.Read(source, default, out int matrix);
        int start = MachineTools.NextRecord(source, matrix);
        int secondVertex = start + 2 + 5 + 13 + 13 + 13;
        byte[] blue = new byte[13];
        blue[0] = 4;
        BinaryPrimitives.WriteSingleLittleEndian(blue.AsSpan(9), 1);
        source = [..source[..secondVertex], ..blue, ..source[secondVertex..]];

        var error = Assert.Throws<ModelContextProtocol.McpException>(() =>
            OsdSurfaceColors.Transfer(source, start, mesh, 0.001, default));
        Assert.Contains("OSD_SURFACE_COLOR_AMBIGUOUS triangleIndex=0", error.Message);
    }

    [Fact]
    public async Task RetainsUniformColorWhenSignedZeroDiffersAcrossSourceFacets()
    {
        double[] pose = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        var mesh = new OsdMesh([[0, 0, 0], [1, 0, 0], [0, 1, 0], [1, 1, 0]], [[0, 1, 2], [1, 3, 2]]);
        double[] red = [1, 0, 0];
        byte[] source = OsdMeshWriter.Encode(mesh, pose, "The CAM", red, default,
            [red, [1, -0.0, 0]]);
        byte[] replacement = OsdScContainer.Encode(
            new OsdMesh([[0, 0, 20], [1, 0, 20], [0, 1, 20]], [[0, 1, 2]]), default);
        string directory = Directory.CreateTempSubdirectory("osd-signed-color-").FullName;
        string? published = null;
        try
        {
            string target = Path.Combine(directory, "source.osd");
            string edit = Path.Combine(directory, "edit.sc");
            await File.WriteAllBytesAsync(target, source);
            await File.WriteAllBytesAsync(edit, replacement);
            using var result = JsonDocument.Parse(await OsdTools.ReplaceSurface(target, OsdTools.Hash(source),
                edit, OsdTools.Hash(replacement), "osd-local", "mm"));
            published = result.RootElement.GetProperty("path").GetString()!;
            byte[] data = await File.ReadAllBytesAsync(published);
            OsdExchange.Read(data, default, out int matrix);
            int lastColor = -1;
            for (int i = MachineTools.NextRecord(data, matrix); i < data.Length; i = MachineTools.NextRecord(data, i))
                if (data[i] == 4) lastColor = i;
            Assert.True(lastColor >= 0);
            Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(lastColor + 1)));
            Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(lastColor + 5)));
            Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(lastColor + 9)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
            if (published != null) Directory.Delete(Path.GetDirectoryName(published)!, recursive: true);
        }
    }

    [Fact]
    public async Task ReplacesChangedScSurfaceWithoutMovingSourceWireOrSnap()
    {
        double[] pose = [0, -1, 0, 10, 1, 0, 0, 20, 0, 0, 1, 30, 0, 0, 0, 1];
        var originalMesh = new OsdMesh([[0, 0, 0], [1, 0, 0], [0, 1, 0]], [[0, 1, 2]]);
        byte[] source = OsdMeshWriter.Encode(originalMesh, pose, "The CAM", [0.25, 0.5, 0.75], default);
        int wireStart = 299;
        while (source[wireStart] != 5 || source[wireStart + 1] != 0) wireStart = MachineTools.NextRecord(source, wireStart);
        wireStart += 2;
        byte[] snap = new byte[49];
        snap[0] = 8;
        BinaryPrimitives.WriteDoubleLittleEndian(snap.AsSpan(1), 0.5);
        source = [.. source, .. snap];

        var edited = new OsdMesh([[10, 20, 30], [10, 22, 30], [9, 20, 33]], [[0, 1, 2]]);
        byte[] sc = OsdScContainer.Encode(edited, default);
        string directory = Directory.CreateTempSubdirectory("osd-replacement-").FullName;
        string? published = null;
        try
        {
            string target = Path.Combine(directory, "source.osd");
            string replacement = Path.Combine(directory, "edit.sc");
            await File.WriteAllBytesAsync(target, source);
            await File.WriteAllBytesAsync(replacement, sc);
            using var json = JsonDocument.Parse(await OsdTools.ReplaceSurface(target, OsdTools.Hash(source),
                replacement, OsdTools.Hash(sc), "osd-placed", "mm"));
            published = json.RootElement.GetProperty("path").GetString()!;
            byte[] result = await File.ReadAllBytesAsync(published);
            var info = OsdExchange.Read(result, default, out _);
            Assert.Equal(pose, info.matrixRowMajor);
            Assert.Equal(1, info.snapCount);
            Assert.True(OsdTools.SameSurface(edited, OsdMesh.Decode(result, true, default), default));
            int resultWire = 299;
            while (result[resultWire] != 0 || BinaryPrimitives.ReadInt32LittleEndian(result.AsSpan(resultWire + 1)) != 1)
                resultWire = MachineTools.NextRecord(result, resultWire);
            Assert.True(source.AsSpan(wireStart).SequenceEqual(result.AsSpan(resultWire, source.Length - wireStart)));
            int color = 301;
            Assert.Equal(4, result[color]);
            Assert.Equal(source.AsSpan(302, 12).ToArray(), result.AsSpan(color + 1, 12).ToArray());
            Assert.Equal(3, BinaryPrimitives.ReadDoubleLittleEndian(result.AsSpan(146)));
        }
        finally
        {
            Directory.Delete(directory, true);
            if (published != null)
            {
                File.Delete(published);
                Directory.Delete(Path.GetDirectoryName(published)!);
            }
        }
    }

    [Fact]
    public async Task ReplacesSurfaceFromSelectedFacetedStepOccurrence()
    {
        double[] pose = [0, -1, 0, 10, 1, 0, 0, 20, 0, 0, 1, 30, 0, 0, 0, 1];
        var originalMesh = new OsdMesh([[0, 0, 0], [1, 0, 0], [0, 1, 0]], [[0, 1, 2]]);
        byte[] source = OsdMeshWriter.Encode(originalMesh, pose, "The CAM", [0.25, 0.5, 0.75], default);
        byte[] step = System.Text.Encoding.UTF8.GetBytes(FacetedAssembly);
        string directory = Directory.CreateTempSubdirectory("osd-step-replacement-").FullName;
        string? published = null;
        try
        {
            string target = Path.Combine(directory, "source.osd");
            string replacement = Path.Combine(directory, "replacement.step");
            await File.WriteAllBytesAsync(target, source);
            await File.WriteAllBytesAsync(replacement, step);

            using var json = JsonDocument.Parse(await OsdTools.ReplaceSurface(target, OsdTools.Hash(source),
                replacement, OsdTools.Hash(step), "osd-placed", "mm", stepPartIndex: 1));
            published = json.RootElement.GetProperty("path").GetString()!;
            byte[] result = await File.ReadAllBytesAsync(published);
            var info = OsdExchange.Read(result, default, out _);
            Assert.Equal(pose, info.matrixRowMajor);
            var placed = OsdMesh.Decode(result, true, default);
            Assert.Equal(4, placed.Triangles.Length);
            var points = placed.Vertices.OrderBy(p => p[0]).ThenBy(p => p[1]).ThenBy(p => p[2]).ToArray();
            Assert.Collection(points,
                p => Assert.Equal(new double[] { 13, 25, 38 }, p),
                p => Assert.Equal(new double[] { 13, 25, 39 }, p),
                p => Assert.Equal(new double[] { 13, 26, 38 }, p),
                p => Assert.Equal(new double[] { 14, 25, 38 }, p));
        }
        finally
        {
            Directory.Delete(directory, true);
            if (published != null)
            {
                File.Delete(published);
                Directory.Delete(Path.GetDirectoryName(published)!);
            }
        }
    }
    [Fact]
    public async Task TransfersColorsAcrossRetriangulatedScAndSplitsCrossingColorBoundary()
    {
        double[] pose = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        var original = new OsdMesh([[0, 0, 0], [1, 0, 0], [1, 1, 0], [0, 1, 0], [2, 0, 0], [2, 1, 0]],
            [[0, 1, 2], [0, 2, 3], [1, 4, 5], [1, 5, 2]]);
        double[] red = [1, 0, 0], blue = [0, 0, 1];
        byte[] source = OsdMeshWriter.Encode(original, pose, "The CAM", red, default,
            [red, red, blue, blue], writeWire: false);
        double[][] shiftedVertices = original.Vertices.Select(p => new[] { p[0], p[1], 0.005 }).ToArray();
        var changed = new OsdMesh(shiftedVertices, [[1, 4, 2], [4, 5, 2], [0, 1, 3], [1, 2, 3]]);
        byte[] sc = OsdScContainer.Encode(changed, default);
        string directory = Directory.CreateTempSubdirectory("osd-color-transfer-").FullName;
        string? published = null;
        try
        {
            string target = Path.Combine(directory, "source.osd");
            string replacement = Path.Combine(directory, "replacement.sc");
            await File.WriteAllBytesAsync(target, source);
            await File.WriteAllBytesAsync(replacement, sc);
            using var json = JsonDocument.Parse(await OsdTools.ReplaceSurface(target, OsdTools.Hash(source),
                replacement, OsdTools.Hash(sc), "osd-local", "mm", colorToleranceMm: 0.01));
            published = json.RootElement.GetProperty("path").GetString()!;
            byte[] result = await File.ReadAllBytesAsync(published);

            OsdExchange.Read(result, default, out int offset);
            var vertexColors = new List<(float R, float G, float B)>();
            (float R, float G, float B) current = default;
            for (int i = MachineTools.NextRecord(result, offset); i < result.Length;
                 i = MachineTools.NextRecord(result, i))
            {
                if (result[i] == 4)
                    current = (BinaryPrimitives.ReadSingleLittleEndian(result.AsSpan(i + 1)),
                        BinaryPrimitives.ReadSingleLittleEndian(result.AsSpan(i + 5)),
                        BinaryPrimitives.ReadSingleLittleEndian(result.AsSpan(i + 9)));
                if (result[i] == 3) vertexColors.Add(current);
            }
            Assert.Equal(Enumerable.Repeat((0f, 0f, 1f), 6).Concat(Enumerable.Repeat((1f, 0f, 0f), 6)),
                vertexColors);

            var crossing = new OsdMesh(original.Vertices, [[0, 4, 3]]);
            OsdExchange.Read(source, default, out int sourceMatrix);
            var split = OsdSurfaceColors.Transfer(source, MachineTools.NextRecord(source, sourceMatrix),
                crossing, 0.001, default);
            Assert.True(split.Mesh.Triangles.Length > crossing.Triangles.Length);
            Assert.Contains(split.Colors, rgb => rgb.SequenceEqual(red));
            Assert.Contains(split.Colors, rgb => rgb.SequenceEqual(blue));
        }
        finally
        {
            Directory.Delete(directory, true);
            if (published != null)
            {
                File.Delete(published);
                Directory.Delete(Path.GetDirectoryName(published)!);
            }
        }
    }

    [Fact]
    public void SplitsTiltedColorBandByProjectedCoverageAndRejectsCoincidentConflictingColors()
    {
        double[] pose = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        double[] red = [1, 0, 0], blue = [0, 0, 1];
        var striped = new OsdMesh(
            [[0, 0, 0], [0.205, 0, 0.001], [0.215, 0, -0.001], [1, 0, 0],
                [0, 1, 0], [0.205, 1, 0.001], [0.215, 1, -0.001], [1, 1, 0]],
            [[0, 1, 4], [1, 5, 4], [1, 2, 5], [2, 6, 5], [2, 3, 6], [3, 7, 6]]);
        var target = new OsdMesh([[0, 0, 0.0005], [1, 0, 0.0005], [0, 1, 0.0005]], [[0, 1, 2]]);

        byte[] source = OsdMeshWriter.Encode(striped, pose, "The CAM", red, default,
            [red, red, blue, blue, red, red], writeWire: false);
        OsdExchange.Read(source, default, out int sourceMatrix);
        var split = OsdSurfaceColors.Transfer(source, MachineTools.NextRecord(source, sourceMatrix),
            target, 0.002, default);
        byte[] encoded = OsdMeshWriter.Encode(split.Mesh, pose, "The CAM", red, default,
            split.Colors, writeWire: false);
        var roundTrip = OsdMesh.Decode(encoded, placed: false, default);
        double totalArea = 0, blueArea = 0;
        for (int i = 0; i < roundTrip.Triangles.Length; i++)
        {
            int[] triangle = roundTrip.Triangles[i];
            double[] a = roundTrip.Vertices[triangle[0]], b = roundTrip.Vertices[triangle[1]],
                c = roundTrip.Vertices[triangle[2]];
            Assert.Equal((double)0.0005f, a[2]);
            Assert.Equal(a[2], b[2]);
            Assert.Equal(a[2], c[2]);
            double area = ((b[0] - a[0]) * (c[1] - a[1]) - (c[0] - a[0]) * (b[1] - a[1])) / 2;
            Assert.True(area > 0);
            totalArea += area;
            if (split.Colors[i].SequenceEqual(blue)) blueArea += area;
        }
        Assert.Equal(0.5, totalArea, 7);
        Assert.Equal(0.0079, blueArea, 7);

        var overlapping = new OsdMesh(target.Vertices, [[0, 1, 2], [0, 1, 2]]);
        byte[] conflicting = OsdMeshWriter.Encode(overlapping, pose, "The CAM", red, default,
            [red, blue], writeWire: false);
        OsdExchange.Read(conflicting, default, out int conflictingMatrix);
        var error = Assert.Throws<ModelContextProtocol.McpException>(() => OsdSurfaceColors.Transfer(
            conflicting, MachineTools.NextRecord(conflicting, conflictingMatrix), target, 0.002, default));
        Assert.Contains("OSD_SURFACE_COLOR_AMBIGUOUS triangleIndex=0", error.Message);
    }

    [Fact]
    public async Task OverridesOneAmbiguousInputTriangleAndKeepsAutomaticColorForTheOther()
    {
        double[] pose = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        double[] red = [1, 0, 0], blue = [0, 0, 1], green = [0, 1, 0];
        double[][] vertices = [[0, 0, 0], [1, 0, 0], [0, 1, 0], [2, 0, 0], [3, 0, 0], [2, 1, 0]];
        var sourceMesh = new OsdMesh(vertices, [[0, 1, 2], [0, 1, 2], [3, 4, 5]]);
        var inputMesh = new OsdMesh(vertices, [[0, 1, 2], [3, 4, 5]]);
        byte[] source = OsdMeshWriter.Encode(sourceMesh, pose, "The CAM", red, default,
            [red, blue, red], writeWire: false);
        byte[] sc = OsdScContainer.Encode(inputMesh, default);
        string directory = Directory.CreateTempSubdirectory("osd-color-overrides-").FullName;
        string? published = null;
        try
        {
            string target = Path.Combine(directory, "source.osd");
            string replacement = Path.Combine(directory, "replacement.sc");
            await File.WriteAllBytesAsync(target, source);
            await File.WriteAllBytesAsync(replacement, sc);
            var manual = new OsdTools.SurfaceColorOverride(0, green);
            Task<string> Replace(OsdTools.SurfaceColorOverride?[]? overrides = null, double[][]? colors = null) =>
                OsdTools.ReplaceSurface(target, OsdTools.Hash(source), replacement, OsdTools.Hash(sc),
                    "osd-local", "mm", triangleColors: colors, colorOverrides: overrides);
            Assert.Contains("OSD_SURFACE_COLOR_AMBIGUOUS triangleIndex=0",
                (await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => Replace())).Message);
            Assert.Contains("Specify either",
                (await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => Replace([manual], [green, red]))).Message);
            Assert.Contains("duplicate triangleIndex",
                (await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => Replace([manual, manual]))).Message);
            Assert.Contains("outside the input mesh",
                (await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => Replace([new(2, green)]))).Message);
            Assert.Contains("components between 0 and 1",
                (await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => Replace([new(0, [0, 2, 0])]))).Message);

            using var json = JsonDocument.Parse(await Replace([manual]));
            published = json.RootElement.GetProperty("path").GetString()!;
            Assert.Equal(1, json.RootElement.GetProperty("colorOverridesApplied").GetInt32());
            byte[] result = await File.ReadAllBytesAsync(published);
            OsdExchange.Read(result, default, out int matrix);
            var facetColors = new List<(float R, float G, float B)>();
            (float R, float G, float B) color = default;
            for (int i = MachineTools.NextRecord(result, matrix); i < result.Length;
                 i = MachineTools.NextRecord(result, i))
            {
                if (result[i] == 4)
                    color = (BinaryPrimitives.ReadSingleLittleEndian(result.AsSpan(i + 1)),
                        BinaryPrimitives.ReadSingleLittleEndian(result.AsSpan(i + 5)),
                        BinaryPrimitives.ReadSingleLittleEndian(result.AsSpan(i + 9)));
                if (result[i] == 2) facetColors.Add(color);
            }
            Assert.Equal(new[] { (0f, 1f, 0f), (1f, 0f, 0f) }, facetColors);
        }
        finally
        {
            Directory.Delete(directory, true);
            if (published != null)
            {
                File.Delete(published);
                Directory.Delete(Path.GetDirectoryName(published)!);
            }
        }
    }

    private const string FacetedAssembly = """
        ISO-10303-21;
        HEADER;
        FILE_DESCRIPTION(('Synthetic tetrahedron assembly'),'2;1');
        FILE_NAME('fixture.step','2026-01-01T00:00:00',(''),(''),'','','');
        FILE_SCHEMA(('AUTOMOTIVE_DESIGN'));
        ENDSEC;
        DATA;
        #1=APPLICATION_CONTEXT('automotive design');
        #2=APPLICATION_PROTOCOL_DEFINITION('international standard','automotive_design',2000,#1);
        #3=PRODUCT_DEFINITION_CONTEXT('part definition',#1,'design');
        #4=PRODUCT_CONTEXT('',#1,'mechanical');
        #5=PRODUCT('Root','Root','',(#4));
        #6=PRODUCT('Group','Group','',(#4));
        #7=PRODUCT('Tetrahedron','Tetrahedron','',(#4));
        #8=PRODUCT_DEFINITION_FORMATION('','',#5);
        #9=PRODUCT_DEFINITION_FORMATION('','',#6);
        #10=PRODUCT_DEFINITION_FORMATION('','',#7);
        #11=PRODUCT_DEFINITION('design','',#8,#3);
        #12=PRODUCT_DEFINITION('design','',#9,#3);
        #13=PRODUCT_DEFINITION('design','',#10,#3);
        #14=PRODUCT_DEFINITION_SHAPE('','',#11);
        #15=PRODUCT_DEFINITION_SHAPE('','',#12);
        #16=PRODUCT_DEFINITION_SHAPE('','',#13);
        #17=SHAPE_DEFINITION_REPRESENTATION(#14,#30);
        #18=SHAPE_DEFINITION_REPRESENTATION(#15,#31);
        #19=SHAPE_DEFINITION_REPRESENTATION(#16,#32);
        #20=NEXT_ASSEMBLY_USAGE_OCCURRENCE('Group B','Group B','',#11,#12,$);
        #21=NEXT_ASSEMBLY_USAGE_OCCURRENCE('Group A','Group A','',#11,#12,$);
        #22=NEXT_ASSEMBLY_USAGE_OCCURRENCE('Part','Part','',#12,#13,$);
        #30=SHAPE_REPRESENTATION('',(#60,#61,#62),#54);
        #31=SHAPE_REPRESENTATION('',(#60,#63),#54);
        #32=FACETED_BREP_SHAPE_REPRESENTATION('',(#60,#100),#54);
        #40=PRODUCT_DEFINITION_SHAPE('','',#20);
        #41=PRODUCT_DEFINITION_SHAPE('','',#21);
        #42=PRODUCT_DEFINITION_SHAPE('','',#22);
        #43=ITEM_DEFINED_TRANSFORMATION('','',#60,#62);
        #44=ITEM_DEFINED_TRANSFORMATION('','',#60,#61);
        #45=ITEM_DEFINED_TRANSFORMATION('','',#60,#63);
        #46=(REPRESENTATION_RELATIONSHIP('','',#31,#30)
             REPRESENTATION_RELATIONSHIP_WITH_TRANSFORMATION(#43) SHAPE_REPRESENTATION_RELATIONSHIP());
        #47=(REPRESENTATION_RELATIONSHIP('','',#31,#30)
             REPRESENTATION_RELATIONSHIP_WITH_TRANSFORMATION(#44) SHAPE_REPRESENTATION_RELATIONSHIP());
        #48=(REPRESENTATION_RELATIONSHIP('','',#32,#31)
             REPRESENTATION_RELATIONSHIP_WITH_TRANSFORMATION(#45) SHAPE_REPRESENTATION_RELATIONSHIP());
        #49=CONTEXT_DEPENDENT_SHAPE_REPRESENTATION(#46,#40);
        #55=CONTEXT_DEPENDENT_SHAPE_REPRESENTATION(#47,#41);
        #56=CONTEXT_DEPENDENT_SHAPE_REPRESENTATION(#48,#42);
        #50=(LENGTH_UNIT() NAMED_UNIT(*) SI_UNIT(.MILLI.,.METRE.));
        #51=(NAMED_UNIT(*) PLANE_ANGLE_UNIT() SI_UNIT($,.RADIAN.));
        #52=(NAMED_UNIT(*) SI_UNIT($,.STERADIAN.) SOLID_ANGLE_UNIT());
        #53=UNCERTAINTY_MEASURE_WITH_UNIT(LENGTH_MEASURE(1.E-6),#50,'distance_accuracy_value','');
        #54=(GEOMETRIC_REPRESENTATION_CONTEXT(3) GLOBAL_UNCERTAINTY_ASSIGNED_CONTEXT((#53))
             GLOBAL_UNIT_ASSIGNED_CONTEXT((#50,#51,#52)) REPRESENTATION_CONTEXT('','3D'));
        #60=AXIS2_PLACEMENT_3D('',#64,#68,#69);
        #61=AXIS2_PLACEMENT_3D('',#65,#68,#69);
        #62=AXIS2_PLACEMENT_3D('',#66,#68,#70);
        #63=AXIS2_PLACEMENT_3D('',#67,#68,#69);
        #64=CARTESIAN_POINT('',(0.,0.,0.));
        #65=CARTESIAN_POINT('',(1.E1,20.,30.));
        #66=CARTESIAN_POINT('',(-12.,8.000000123,41.));
        #67=CARTESIAN_POINT('',(2.,3.,5.));
        #68=DIRECTION('',(0.,0.,1.));
        #69=DIRECTION('',(1.,0.,0.));
        #70=DIRECTION('',(0.,1.,0.));
        #71=DIRECTION('',(0.,0.,-1.));
        #72=DIRECTION('',(0.,-1.,0.));
        #73=DIRECTION('',(-1.,0.,0.));
        #74=DIRECTION('',(0.5773502691896258,0.5773502691896258,0.5773502691896258));
        #75=DIRECTION('',(-0.7071067811865475,0.7071067811865475,0.));
        #90=CARTESIAN_POINT('',(1.,2.,3.));
        #91=CARTESIAN_POINT('',(2.,2.,3.));
        #92=CARTESIAN_POINT('',(1.,3.,3.));
        #93=CARTESIAN_POINT('',(1.,2.,4.));
        #100=FACETED_BREP('Tetrahedron',#101);
        #101=CLOSED_SHELL('',(#113,#110,#112,#111));
        #110=FACE_SURFACE('',(#120),#130,.T.);
        #111=FACE_SURFACE('',(#121),#131,.T.);
        #112=FACE_SURFACE('',(#122),#132,.T.);
        #113=FACE_SURFACE('',(#123),#133,.T.);
        #120=FACE_OUTER_BOUND('',#140,.T.);
        #121=FACE_OUTER_BOUND('',#141,.T.);
        #122=FACE_OUTER_BOUND('',#142,.T.);
        #123=FACE_OUTER_BOUND('',#143,.T.);
        #130=PLANE('',#150);
        #131=PLANE('',#151);
        #132=PLANE('',#152);
        #133=PLANE('',#153);
        #140=POLY_LOOP('',(#90,#92,#91));
        #141=POLY_LOOP('',(#90,#91,#93));
        #142=POLY_LOOP('',(#90,#93,#92));
        #143=POLY_LOOP('',(#91,#92,#93));
        #150=AXIS2_PLACEMENT_3D('',#90,#71,#70);
        #151=AXIS2_PLACEMENT_3D('',#90,#72,#69);
        #152=AXIS2_PLACEMENT_3D('',#90,#73,#68);
        #153=AXIS2_PLACEMENT_3D('',#91,#74,#75);
        ENDSEC;
        END-ISO-10303-21;
        """;
}
