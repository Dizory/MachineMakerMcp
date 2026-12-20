using System.Buffers.Binary;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class OsdGroupingTests
{
    private static readonly double[] Identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
    private static readonly double[] Pose =
        [0.6, -0.8, 0, 10, 0.8, 0.6, 0, 20, 0, 0, 1, 30, 0, 0, 0, 1];

    private static byte[] Triangle(double[] pose) => OsdMeshWriter.Encode(
        new OsdMesh([[0, 0, 0], [1, 0, 0], [0, 1, 0]], [[0, 1, 2]]),
        pose, "The CAM", [0.6, 0.6, 0.6], default);

    [Fact]
    public void GroupMovesLinesAndSnapsAndKeepsEmptyOccurrences()
    {
        byte[] first = Triangle(Identity);
        _ = OsdExchange.Read(first, default, out int firstMatrix);
        byte[] empty = first[..(firstMatrix + 129)];
        byte[] line = [0, 1, 0, 0, 0, 3, .. new byte[12], 3, .. new byte[12], 1];
        BinaryPrimitives.WriteSingleLittleEndian(line.AsSpan(19), 1f);
        byte[] snap = new byte[49];
        snap[0] = 8;
        BinaryPrimitives.WriteDoubleLittleEndian(snap.AsSpan(1), 1);
        BinaryPrimitives.WriteDoubleLittleEndian(snap.AsSpan(25), 1);
        byte[] second = [.. Triangle(Pose), .. line, .. snap];

        var group = OsdGrouping.Combine([empty, first, second], null, default);
        var summary = OsdExchange.Read(group.Bytes, default, out _);
        Assert.Equal(Pose, group.RelativeMatrices[2]);
        Assert.Equal("paired", OsdSurfaceOrder.Measure(group.Bytes, 105, Identity, default).ShadeWire);
        Assert.Equal(6, summary.surfaceVertices);
        Assert.Equal(1, summary.snapCount);
        Assert.InRange(group.MaxFloat32Error, 1e-8, 2e-6);
        Assert.Equal(10, BinaryPrimitives.ReadSingleLittleEndian(group.Bytes.AsSpan(group.Bytes.Length - snap.Length - line.Length + 6)));
        var snapValues = new double[6];
        OsdSnapRecord.Project(8, group.Bytes.AsSpan(group.Bytes.Length - 48), null, snapValues);
        Assert.Equal(new double[] {10.6, 20.8, 30, 0.6, 0.8, 0}, snapValues);
        Assert.True(OsdExchange.Read(OsdGrouping.Combine([empty, empty], null, default).Bytes, default, out _).metadataOnly);
    }

    [Fact]
    public void GroupKeepsWireColorsAndSnapOrderAcrossMembers()
    {
        byte[] Member(float red)
        {
            byte[] body = Triangle(Identity);
            BinaryPrimitives.WriteSingleLittleEndian(body.AsSpan(302), red);
            byte[] snap = new byte[49];
            snap[0] = 8;
            BinaryPrimitives.WriteDoubleLittleEndian(snap.AsSpan(1), red);
            BinaryPrimitives.WriteDoubleLittleEndian(snap.AsSpan(25), 1);
            // The stroke inherits the last surface color in each member.
            return [.. body, .. snap];
        }
        byte[] bytes = OsdGrouping.Combine([Member(0.1f), Member(0.9f)], null, default).Bytes;
        var colors = new List<float>();
        var snaps = new List<double>();
        var passes = new List<byte>();
        float red = 0;
        for (int i = 234; i < bytes.Length; i = MachineTools.NextRecord(bytes, i))
        {
            if (bytes[i] == 5) passes.Add(bytes[i + 1]);
            if (bytes[i] == 4) red = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i + 1));
            if (bytes[i] == 0) colors.Add(red);
            if (bytes[i] == 8) snaps.Add(BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(i + 1)));
        }
        Assert.Equal(new byte[] { 1, 0 }, passes);
        Assert.Equal(new float[] { 0.1f, 0.9f, 0.1f, 0.9f }, colors);
        Assert.Equal(new double[] { 0.1f, 0.9f }, snaps);
    }

    [Fact]
    public void SwissAllowsArbitraryRotationWithBothFlags()
    {
        byte[][] sources = [Triangle(Identity), Triangle(Pose)];
        Assert.Throws<McpException>(() => SwissOsdGroup.Combine(sources, default, true, out _));

        var bytes = SwissOsdGroup.Combine(sources, default, true, true, out var offsets, out var rotations);
        Assert.Equal(new double[] { 10, 20, 30 }, offsets[1]);
        Assert.Equal(new double[] { 0.6, -0.8, 0, 0.8, 0.6, 0, 0, 0, 1 }, rotations[1]);
        Assert.Equal(6, OsdExchange.Read(bytes, default, out _).surfaceVertices);
    }

    [Fact]
    public async Task ImportCopiesAndPinsAssemblyAndCoordinateSystems()
    {
        var temp = Directory.CreateTempSubdirectory();
        string? published = null;
        try
        {
            string model = Path.Combine(temp.FullName, "part.osd");
            byte[] original = Triangle(Pose);
            await File.WriteAllBytesAsync(model, original);
            string command = Path.Combine(temp.FullName, "import.json");
            var input = new
            {
                STGeomRoot = new { Name = "Root", Items = new[] { new { Model = "part.osd" }, new { Model = model } } },
                CoordinateSystems = new[] { new { Name = "Base", IsBaseCS = true, Matrix = Pose } }
            };
            await File.WriteAllTextAsync(command, JsonSerializer.Serialize(input));

            using var result = JsonDocument.Parse(await OsdTools.ImportGeometriesManifest(command));
            string manifest = result.RootElement.GetProperty("manifestPath").GetString()!;
            published = Path.GetDirectoryName(manifest);
            var contents = AssemblyTools.ParsePinnedManifest(await File.ReadAllBytesAsync(manifest),
                result.RootElement.GetProperty("manifestSha256").GetString()!);
            var asset = Assert.Single(contents.Models);
            Assert.Equal(3, contents.Nodes.Length);
            Assert.Equal(asset.Path, contents.Nodes[1].Model);
            Assert.Equal(asset.Path, contents.Nodes[2].Model);
            Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(published!, asset.Path)));
            Assert.Equal(original, await File.ReadAllBytesAsync(model));
            string coordinates = result.RootElement.GetProperty("coordinateSystemsPath").GetString()!;
            using var frames = JsonDocument.Parse(await File.ReadAllBytesAsync(coordinates));
            Assert.Equal(10, frames.RootElement.GetProperty("coordinateSystems")[0].GetProperty("matrixRowMajor")[3].GetDouble());
        }
        finally
        {
            if (published != null) Directory.Delete(published, recursive: true);
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ReexpressesOsdAndFramesInExplicitCoordinateSystemInsideDataDirectory()
    {
        var temp = Directory.CreateTempSubdirectory();
        string? published = null;
        try
        {
            string dataDirectory = temp.CreateSubdirectory("data").FullName;
            string model = Path.Combine(dataDirectory, "part.osd");
            string outside = Path.Combine(temp.CreateSubdirectory("data-other").FullName, "part.osd");
            byte[] original = Triangle(Pose);
            await File.WriteAllBytesAsync(model, original);
            await File.WriteAllBytesAsync(outside, original);
            string command = Path.Combine(temp.FullName, "import.json");
            double[] selected = [0, -1, 0, 10, 1, 0, 0, 20, 0, 0, 1, 30, 0, 0, 0, 1];
            double[] expected = [0.8, 0.6, 0, 0, -0.6, 0.8, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
            string Command(string source) => JsonSerializer.Serialize(new
            {
                STGeomRoot = new { Model = source },
                CoordinateSystems = new[]
                {
                    new { Name = "Base", IsBaseCS = true, Matrix = Array.Empty<double>() },
                    new { Name = "Fixture", IsBaseCS = false, Matrix = selected }
                }
            });
            await File.WriteAllTextAsync(command, Command(model));

            using var response = JsonDocument.Parse(await OsdTools.ImportGeometriesManifest(command,
                dataDirectory: dataDirectory, applyCoordinateSystemIndex: 1));
            string manifestPath = response.RootElement.GetProperty("manifestPath").GetString()!;
            published = Path.GetDirectoryName(manifestPath);
            var contents = AssemblyTools.ParsePinnedManifest(await File.ReadAllBytesAsync(manifestPath),
                response.RootElement.GetProperty("manifestSha256").GetString()!);
            var asset = Assert.Single(contents.Models);
            byte[] bytes = await File.ReadAllBytesAsync(Path.Combine(published!, asset.Path));
            var summary = OsdExchange.Read(bytes, default, out _);
            Assert.Equal(expected, summary.matrixRowMajor);
            Assert.Equal(asset.Sha256, summary.sha256);
            Assert.Equal(OsdExchange.Read(original, default, out _).payloadSha256, summary.payloadSha256);
            Assert.Equal(original, await File.ReadAllBytesAsync(model));
            using var sidecar = JsonDocument.Parse(await File.ReadAllBytesAsync(
                response.RootElement.GetProperty("coordinateSystemsPath").GetString()!));
            var frames = sidecar.RootElement.GetProperty("coordinateSystems");
            Assert.Equal(0, sidecar.RootElement.GetProperty("baseCoordinateSystemIndex").GetInt32());
            Assert.Equal(1, sidecar.RootElement.GetProperty("applyCoordinateSystemIndex").GetInt32());
            Assert.Empty(frames[0].GetProperty("sourceMatrix").EnumerateArray());
            Assert.Equal(selected, frames[1].GetProperty("matrixRowMajor").Deserialize<double[]>());
            Assert.Equal(Identity, frames[1].GetProperty("resultMatrixRowMajor").Deserialize<double[]>());
            var modelFrames = sidecar.RootElement.GetProperty("models")[0];
            Assert.Equal(Pose, modelFrames.GetProperty("sourceMatrixRowMajor").Deserialize<double[]>());
            Assert.Equal(expected, modelFrames.GetProperty("resultMatrixRowMajor").Deserialize<double[]>());

            await File.WriteAllTextAsync(command, Command(outside));
            var absolute = await Assert.ThrowsAsync<McpException>(() =>
                OsdTools.ImportGeometriesManifest(command, dataDirectory: dataDirectory));
            Assert.Equal("IMPORT_GEOMETRIES_MODEL", absolute.Message);
            await File.WriteAllTextAsync(command, Command("../data-other/part.osd"));
            var relative = await Assert.ThrowsAsync<McpException>(() =>
                OsdTools.ImportGeometriesManifest(command, dataDirectory: dataDirectory));
            Assert.Equal("IMPORT_GEOMETRIES_MODEL", relative.Message);
        }
        finally
        {
            if (published != null) Directory.Delete(published, recursive: true);
            temp.Delete(recursive: true);
        }
    }
}
