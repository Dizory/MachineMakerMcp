using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class OsdPackageTests
{
    private static readonly double[] Placement =
    [
        1, 0, 0, 31,
        0, 1, 0, -7,
        0, 0, 1, 4,
        0, 0, 0, 1
    ];

    [Fact]
    public async Task WritesIndependentCopiesForEveryOccurrenceAndSupportsLayoutPreview()
    {
        if (!OperatingSystem.IsWindows()) return;
        var source = Directory.CreateTempSubdirectory("mm-package-test-");
        string? output = null;
        try
        {
            byte[] surface = SyntheticOsd(Primitive(4, 3));
            byte[] empty = SyntheticOsd([5, 0]);
            string surfacePath = Path.Combine(source.FullName, "body.osd");
            string emptyPath = Path.Combine(source.FullName, "axis.osd");
            await File.WriteAllBytesAsync(surfacePath, surface);
            await File.WriteAllBytesAsync(emptyPath, empty);
            var body = new OsdPackageItem(surfacePath, Digest(surface));
            var axis = new OsdPackageItem(emptyPath, Digest(empty), AllowEmptyAxis: true);

            using var response = JsonDocument.Parse(await OsdTools.CreatePackage([body, axis, body]));
            JsonElement root = response.RootElement;
            string manifestPath = root.GetProperty("manifestPath").GetString()!;
            output = Path.GetDirectoryName(manifestPath)!;
            Assert.NotEqual(source.FullName, output);
            Assert.Equal("assembly.mm.json", Path.GetFileName(manifestPath));
            Assert.Equal("unknown", root.GetProperty("units").GetString());
            Assert.False(root.GetProperty("camVerified").GetBoolean());
            Assert.Contains("preview_machine_layout", root.GetProperty("warning").GetString());
            byte[] manifest = await File.ReadAllBytesAsync(manifestPath);
            string manifestSha256 = root.GetProperty("manifestSha256").GetString()!;
            Assert.Equal(Digest(manifest), manifestSha256);
            using var assembly = JsonDocument.Parse(manifest);
            JsonElement nodes = assembly.RootElement.GetProperty("nodes");
            JsonElement models = assembly.RootElement.GetProperty("models");
            JsonElement entries = root.GetProperty("entries");
            Assert.Equal(4, nodes.GetArrayLength());
            Assert.Equal(3, models.GetArrayLength());
            Assert.Equal(3, entries.GetArrayLength());
            Assert.Equal("", nodes[0].GetProperty("id").GetString());
            Assert.Equal(JsonValueKind.Null, nodes[0].GetProperty("parent").ValueKind);
            for (int i = 0; i < entries.GetArrayLength(); i++)
            {
                JsonElement entry = entries[i];
                byte[] expected = i == 1 ? empty : surface;
                string file = $"part-{i + 1:D4}.osd";
                string id = $"/Items/{i}";
                Assert.Equal(id, entry.GetProperty("nodeId").GetString());
                Assert.Equal(file, entry.GetProperty("file").GetString());
                Assert.Equal(i == 1 ? "EMPTY_AXIS" : "ok", entry.GetProperty("status").GetString());
                Assert.Equal(Digest(expected), entry.GetProperty("sha256").GetString());
                Assert.Equal(Placement, entry.GetProperty("matrixRowMajor").EnumerateArray().Select(v => v.GetDouble()));
                Assert.Equal(expected, await File.ReadAllBytesAsync(Path.Combine(output, file)));
                Assert.Equal(id, nodes[i + 1].GetProperty("id").GetString());
                Assert.Equal("", nodes[i + 1].GetProperty("parent").GetString());
                Assert.Equal(file, nodes[i + 1].GetProperty("model").GetString());
                Assert.Equal(file, models[i].GetProperty("path").GetString());
                Assert.Equal(Digest(expected), models[i].GetProperty("sha256").GetString());
            }

            JsonElement layout = JsonSerializer.SerializeToElement(new
            {
                manifestSha256,
                nodes = new[]
                {
                    new { id = "Base", parent = (string?)null },
                    new { id = "X", parent = (string?)"Base" },
                    new { id = "Y", parent = (string?)"X" },
                    new { id = "Z", parent = (string?)"Y" }
                },
                bindings = new[]
                {
                    new { nodeId = "/Items/0", target = "Base" },
                    new { nodeId = "/Items/1", target = "Y" },
                    new { nodeId = "/Items/2", target = "Z" }
                }
            });
            using var preview = JsonDocument.Parse(await AssemblyTools.PreviewMachineLayout(manifestPath, layout, default));
            Assert.Equal(3, preview.RootElement.GetProperty("assignments").GetArrayLength());
            Assert.Equal(surface, await File.ReadAllBytesAsync(surfacePath));
            Assert.Equal(empty, await File.ReadAllBytesAsync(emptyPath));
        }
        finally
        {
            if (output != null) Directory.Delete(output, recursive: true);
            source.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("empty", false, "OSD_PACKAGE_EMPTY_AXIS")]
    [InlineData("lines", false, "OSD_PACKAGE_NO_SURFACE")]
    [InlineData("lines", true, "OSD_PACKAGE_NO_SURFACE")]
    [InlineData("surface", true, "OSD_PACKAGE_EXPECTED_EMPTY_AXIS")]
    [InlineData("truncated", true, "OSD_INVALID")]
    public async Task RejectsInvalidPackageMembers(string kind, bool allowEmptyAxis, string code)
    {
        if (!OperatingSystem.IsWindows()) return;
        var source = Directory.CreateTempSubdirectory("mm-package-test-");
        try
        {
            byte[] contents = SyntheticOsd(kind switch
            {
                "empty" => [5, 0],
                "lines" => Primitive(1, 2),
                "surface" => Primitive(4, 3),
                "truncated" => [5],
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            });
            string path = Path.Combine(source.FullName, "asset.osd");
            await File.WriteAllBytesAsync(path, contents);

            var exception = await Assert.ThrowsAsync<McpException>(() =>
                OsdTools.CreatePackage([new(path, Digest(contents), allowEmptyAxis)], "mm"));
            Assert.Equal(code, exception.Message);
        }
        finally
        {
            source.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task VerifiesEveryOccurrenceDigest()
    {
        if (!OperatingSystem.IsWindows()) return;
        var source = Directory.CreateTempSubdirectory("mm-package-test-");
        try
        {
            byte[] contents = SyntheticOsd(Primitive(4, 3));
            string path = Path.Combine(source.FullName, "asset.osd");
            await File.WriteAllBytesAsync(path, contents);
            var valid = new OsdPackageItem(path, Digest(contents));

            var mismatch = await Assert.ThrowsAsync<McpException>(() =>
                OsdTools.CreatePackage([valid, valid with { SourceSha256 = new string('0', 64) }], "mm"));
            Assert.Equal("OSD_DIGEST_MISMATCH", mismatch.Message);

            var uppercase = await Assert.ThrowsAsync<McpException>(() =>
                OsdTools.CreatePackage([valid with { SourceSha256 = new string('A', 64) }]));
            Assert.Equal("OSD_DIGEST_FORMAT", uppercase.Message);
        }
        finally
        {
            source.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RejectsInvalidUnitsAndItemCountsBeforeReadingSources()
    {
        var item = new OsdPackageItem("unread.osd", new string('0', 64));
        var units = await Assert.ThrowsAsync<McpException>(() => OsdTools.CreatePackage([item], "MM"));
        Assert.Equal("OSD_PACKAGE_UNITS", units.Message);
        var empty = await Assert.ThrowsAsync<McpException>(() => OsdTools.CreatePackage([]));
        Assert.Equal("OSD_PACKAGE_ITEM_COUNT", empty.Message);
        var count = await Assert.ThrowsAsync<McpException>(() =>
            OsdTools.CreatePackage(Enumerable.Repeat(item, 65).ToArray()));
        Assert.Equal("OSD_PACKAGE_ITEM_COUNT", count.Message);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] SyntheticOsd(byte[] payload)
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
                    Placement[4 * row + column]);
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
}
