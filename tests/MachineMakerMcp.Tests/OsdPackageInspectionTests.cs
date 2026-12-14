using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class OsdPackageInspectionTests
{
    private const string ParentId = "/Items/0";
    private const string ChildId = "/Items/0/Items/0";
    private const string BranchId = "/Items/1";
    private const string RepeatedId = "/Items/1/Items/0";

    private sealed record Node(string Id, string? Parent, string? Name, string? Model);
    private sealed record Model(string Path, string? Sha256, string Ch = "not_requested");

    [Theory]
    [InlineData(null, null)]
    [InlineData("node-local", "poses")]
    [InlineData("Base", "basePoses")]
    [InlineData("assembly-zero", "assemblyPoses")]
    public async Task ReportsTreeAndOccurrencePlacementsFromPinnedFiles(string? frame, string? planField)
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("mm-inspect-package-");
        try
        {
            double[] parentMatrix = Translation(100, 25, -5);
            double[] childMatrix = Translation(3, -7, 11);
            byte[] parent = SyntheticOsd(Primitive(4, 3), parentMatrix);
            byte[] child = SyntheticOsd([.. Primitive(4, 3), .. PointSnap()], childMatrix);
            const string parentFile = "parent.osd";
            const string childFile = "детали/деталь 1.osd";
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, parentFile), parent);
            Directory.CreateDirectory(Path.Combine(directory.FullName, "детали"));
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, childFile), child);

            Node[] nodes =
            [
                new("", null, "Сборка", null),
                new(ParentId, "", "Родитель", parentFile),
                new(ChildId, ParentId, "Первая деталь", childFile),
                new(BranchId, "", "Ветка", null),
                new(RepeatedId, BranchId, "Вторая деталь", childFile)
            ];
            byte[] manifest = Manifest(nodes, [new(childFile, Digest(child)), new(parentFile, Digest(parent))], bom: true);
            string path = Path.Combine(directory.FullName, "assembly.mm.json");
            await File.WriteAllBytesAsync(path, manifest);

            using var response = JsonDocument.Parse(await OsdTools.InspectPackage(path, Digest(manifest), frame));
            JsonElement root = response.RootElement;
            Assert.Equal(Digest(manifest), root.GetProperty("manifestSha256").GetString());
            Assert.Equal("mm", root.GetProperty("units").GetString());
            Assert.Equal(frame, root.GetProperty("placementFrame").GetString());

            JsonElement resultNodes = root.GetProperty("nodes");
            Assert.Equal(nodes.Length, resultNodes.GetArrayLength());
            for (int i = 0; i < nodes.Length; i++)
            {
                Assert.Equal(nodes[i].Id, resultNodes[i].GetProperty("id").GetString());
                Assert.Equal(nodes[i].Parent, resultNodes[i].GetProperty("parent").GetString());
                Assert.Equal(nodes[i].Name, resultNodes[i].GetProperty("name").GetString());
            }

            JsonElement entries = root.GetProperty("entries");
            Assert.Equal(3, entries.GetArrayLength());
            AssertEntry(entries[0], nodes[1], Digest(parent), parentMatrix, "ok", false, 3, 0);
            AssertEntry(entries[1], nodes[2], Digest(child), childMatrix, "ok", false, 3, 1);
            AssertEntry(entries[2], nodes[4], Digest(child), childMatrix, "ok", false, 3, 1);

            foreach (string field in new[] { "poses", "basePoses", "assemblyPoses" })
            {
                JsonElement plan = root.GetProperty(field);
                if (field != planField)
                {
                    Assert.Equal(JsonValueKind.Null, plan.ValueKind);
                    continue;
                }

                Assert.Equal("mm", plan.GetProperty("units").GetString());
                if (field != "poses")
                    Assert.Equal(frame, plan.GetProperty("frame").GetString());
                JsonElement placements = plan.GetProperty("placements");
                Assert.Equal(3, placements.GetArrayLength());
                for (int i = 0; i < placements.GetArrayLength(); i++)
                {
                    Assert.Equal(entries[i].GetProperty("nodeId").GetString(),
                        placements[i].GetProperty("nodeId").GetString());
                    AssertMatrix(placements[i], i == 0 ? parentMatrix : childMatrix);
                }
            }

            Assert.Equal(manifest, await File.ReadAllBytesAsync(path));
            Assert.Equal(parent, await File.ReadAllBytesAsync(Path.Combine(directory.FullName, parentFile)));
            Assert.Equal(child, await File.ReadAllBytesAsync(Path.Combine(directory.FullName, childFile)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("unknown", null)]
    [InlineData("mm", "node-local")]
    public async Task ReportsMetadataAndLineOnlyFilesWithoutApprovingEmptyAxes(string units, string? frame)
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("mm-inspect-package-");
        try
        {
            double[] matrix = Translation(1, 2, 3);
            byte[] metadata = SyntheticOsd([5, 0], matrix);
            byte[] lines = SyntheticOsd(Primitive(1, 2), matrix);
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, "metadata.osd"), metadata);
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, "lines.osd"), lines);

            Node axis = new(ParentId, "", "Ось", "metadata.osd");
            Node wire = new(BranchId, "", "Контур", "lines.osd");
            byte[] manifest = Manifest([new("", null, null, null), axis, wire],
                [new(axis.Model!, Digest(metadata)), new(wire.Model!, Digest(lines))], units);
            string path = Path.Combine(directory.FullName, "assembly.mm.json");
            await File.WriteAllBytesAsync(path, manifest);

            using var response = JsonDocument.Parse(await OsdTools.InspectPackage(path, Digest(manifest), frame));
            JsonElement root = response.RootElement;
            Assert.Equal(units, root.GetProperty("units").GetString());
            JsonElement entries = root.GetProperty("entries");
            Assert.Equal(2, entries.GetArrayLength());
            AssertEntry(entries[0], axis, Digest(metadata), matrix, "METADATA_ONLY", true, 0, 0);
            AssertEntry(entries[1], wire, Digest(lines), matrix, "NO_SURFACE", false, 0, 0);

            JsonElement poses = root.GetProperty("poses");
            if (frame == null)
            {
                Assert.Equal(JsonValueKind.Null, poses.ValueKind);
            }
            else
            {
                Assert.False(poses.TryGetProperty("allowEmptyAxes", out _));
                JsonElement placements = poses.GetProperty("placements");
                Assert.Equal(2, placements.GetArrayLength());
                Assert.Equal(axis.Id, placements[0].GetProperty("nodeId").GetString());
                Assert.Equal(wire.Id, placements[1].GetProperty("nodeId").GetString());
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("model-replaced", "OSD_DIGEST_MISMATCH")]
    [InlineData("manifest-replaced", "LAYOUT_MANIFEST_MISMATCH")]
    [InlineData("digest-missing", "OSD_PACKAGE_HASH_REQUIRED")]
    [InlineData("pin-invalid", "LAYOUT_FORMAT")]
    [InlineData("units-unknown", "OSD_PACKAGE_UNITS")]
    [InlineData("frame-unknown", "OSD_PACKAGE_FRAME")]
    public async Task RejectsInvalidPackageOrPlacementRequest(string failure, string code)
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("mm-inspect-package-");
        try
        {
            const string modelFile = "part.osd";
            byte[] payload = Primitive(4, 3);
            byte[] model = SyntheticOsd(payload, Translation(0, 0, 0));
            string modelPath = Path.Combine(directory.FullName, modelFile);
            await File.WriteAllBytesAsync(modelPath, model);

            byte[] manifest = Manifest([new("", null, null, null), new(ParentId, "", null, modelFile)],
                [new(modelFile, failure == "digest-missing" ? null : Digest(model))],
                units: failure == "units-unknown" ? "unknown" : "mm", bom: true);
            string path = Path.Combine(directory.FullName, "assembly.mm.json");
            await File.WriteAllBytesAsync(path, manifest);

            string pin = Digest(manifest);
            string? frame = null;
            switch (failure)
            {
                case "model-replaced":
                    await File.WriteAllBytesAsync(modelPath, SyntheticOsd(payload, Translation(1, 0, 0)));
                    break;
                case "manifest-replaced":
                    await File.WriteAllBytesAsync(path, manifest[Encoding.UTF8.Preamble.Length..]);
                    break;
                case "pin-invalid":
                    pin = new string('A', 64);
                    break;
                case "units-unknown":
                    frame = "Base";
                    break;
                case "frame-unknown":
                    frame = "unknown";
                    break;
            }

            var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.InspectPackage(path, pin, frame));
            Assert.Equal(code, error.Message);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task HonorsCancellationBeforeOpeningFiles()
    {
        var directory = Directory.CreateTempSubdirectory("mm-inspect-package-");
        try
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            string missingPath = Path.Combine(directory.FullName, "missing.mm.json");

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                OsdTools.InspectPackage(missingPath, new string('0', 64), cancellationToken: cancellation.Token));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void AssertEntry(JsonElement entry, Node node, string digest, double[] matrix,
        string status, bool metadataOnly, int surfaceVertices, int points)
    {
        Assert.Equal(node.Id, entry.GetProperty("nodeId").GetString());
        Assert.Equal(node.Parent, entry.GetProperty("parent").GetString());
        Assert.Equal(node.Name, entry.GetProperty("name").GetString());
        Assert.Equal(node.Model, entry.GetProperty("file").GetString());
        Assert.Equal(digest, entry.GetProperty("sha256").GetString());
        AssertMatrix(entry, matrix);
        Assert.Equal(status, entry.GetProperty("status").GetString());
        Assert.Equal(metadataOnly, entry.GetProperty("metadataOnly").GetBoolean());
        Assert.Equal(surfaceVertices, entry.GetProperty("surfaceVertices").GetInt32());
        Assert.Equal(points, entry.GetProperty("snapCount").GetInt32());
        JsonElement snaps = entry.GetProperty("snaps");
        Assert.Equal(points, snaps.GetProperty("points").GetInt32());
        Assert.Equal(0, snaps.GetProperty("lines").GetInt32());
        Assert.Equal(0, snaps.GetProperty("arcs").GetInt32());
    }

    private static void AssertMatrix(JsonElement value, double[] matrix) =>
        Assert.Equal(matrix, value.GetProperty("matrixRowMajor").EnumerateArray().Select(v => v.GetDouble()));

    private static byte[] Manifest(Node[] nodes, Model[] models, string units = "mm", bool bom = false)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            new { schema = "mm.assembly/1", units, nodes, models, diagnostics = Array.Empty<object>() },
            JsonSerializerOptions.Web);
        return bom ? [.. Encoding.UTF8.Preamble, .. json] : json;
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static double[] Translation(double x, double y, double z) =>
    [
        1, 0, 0, x,
        0, 1, 0, y,
        0, 0, 1, z,
        0, 0, 0, 1
    ];

    private static byte[] SyntheticOsd(byte[] payload, double[] matrix)
    {
        const int matrixOffset = 105, payloadOffset = 234;
        byte[] bytes = new byte[payloadOffset + payload.Length];
        "+ The CAM: OpenGL stream file (version 2.00)"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(101), 2);
        bytes[matrixOffset] = 7;
        for (int row = 0; row < 4; row++)
            for (int column = 0; column < 4; column++)
                BinaryPrimitives.WriteDoubleLittleEndian(
                    bytes.AsSpan(matrixOffset + 1 + (4 * column + row) * sizeof(double)),
                    matrix[4 * row + column]);
        payload.CopyTo(bytes, payloadOffset);
        return bytes;
    }

    private static byte[] Primitive(int mode, int vertices)
    {
        byte[] bytes = new byte[5 + 13 * vertices + 1];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), mode);
        for (int i = 0; i < vertices; i++)
        {
            int offset = 5 + 13 * i;
            bytes[offset] = 3;
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 1), i == 1 ? 1 : 0);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 5), i == 2 ? 1 : 0);
        }
        bytes[^1] = 1;
        return bytes;
    }

    private static byte[] PointSnap()
    {
        var snap = new byte[49];
        snap[0] = 8;
        BinaryPrimitives.WriteDoubleLittleEndian(snap.AsSpan(1), 2);
        BinaryPrimitives.WriteDoubleLittleEndian(snap.AsSpan(25), 1);
        return snap;
    }
}
