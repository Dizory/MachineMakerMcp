using System.Buffers.Binary;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissSpindleImagesTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""[null,{"axis":"C2","path":"b.osd","sourceSha256":"x","frame":"axis-local","units":"mm"}]""")]
    [InlineData("""[{"axis":"C1","path":"a.osd","frame":"axis-local","units":"mm"},{"axis":"C2","path":"b.osd","sourceSha256":"x","frame":"axis-local","units":"mm"}]""")]
    public async Task RejectsInvalidShape(string json)
    {
        using var document = JsonDocument.Parse(json);
        var error = await Assert.ThrowsAsync<McpException>(() =>
            OsdTools.ReadSpindleImages(document.RootElement, default));
        Assert.Equal("SWISS_SPINDLE_IMAGES_INVALID", error.Message);
    }

    [Theory]
    [InlineData("C1", "axis-local", "mm")]
    [InlineData("C3", "axis-local", "mm")]
    [InlineData("C2", "Base", "mm")]
    [InlineData("C2", "axis-local", "inch")]
    public async Task RejectsInvalidAxisOrCoordinates(string axis, string frame, string units)
    {
        var input = JsonSerializer.SerializeToElement(new[]
        {
            Entry("C1", "a.osd", "x"),
            Entry(axis, "b.osd", "x", frame: frame, units: units)
        });
        var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.ReadSpindleImages(input, default));
        Assert.Equal("SWISS_SPINDLE_IMAGES_INVALID", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReturnsOriginalSnapshotsInAxisOrder(bool empty)
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("mm-spindle-test-");
        string c1Path = Path.Combine(folder.FullName, "a.osd");
        string c2Path = Path.Combine(folder.FullName, "b.osd");
        try
        {
            byte[] c1 = Osd(1, empty: false);
            byte[] c2 = Osd(-2, empty);
            await File.WriteAllBytesAsync(c1Path, c1);
            await File.WriteAllBytesAsync(c2Path, c2);
            var first = Entry("C1", c1Path, OsdTools.Hash(c1));
            var second = Entry("C2", c2Path, OsdTools.Hash(c2), empty);
            var input = JsonSerializer.SerializeToElement(new[] { second, first });

            var images = await OsdTools.ReadSpindleImages(input, default);
            Assert.Collection(images,
                image => Check(image, "C1", c1, 1, "ok", 1),
                image => Check(image, "C2", c2, -2, empty ? "EMPTY_AXIS" : "ok", empty ? 0 : 1));

            var rejected = JsonSerializer.SerializeToElement(new[]
            {
                first, Entry("C2", c2Path, OsdTools.Hash(c2), !empty)
            });
            var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.ReadSpindleImages(rejected, default));
            Assert.Equal(empty ? "OSD_PACKAGE_EMPTY_AXIS" : "OSD_PACKAGE_EXPECTED_EMPTY_AXIS", error.Message);

            var stale = JsonSerializer.SerializeToElement(new[] { first, Entry("C2", c2Path, OsdTools.Hash(c1), empty) });
            error = await Assert.ThrowsAsync<McpException>(() => OsdTools.ReadSpindleImages(stale, default));
            Assert.Equal("OSD_DIGEST_MISMATCH", error.Message);
        }
        finally
        {
            File.Delete(c1Path);
            File.Delete(c2Path);
            folder.Delete();
        }
    }

    private static object Entry(string axis, string path, string sourceSha256, bool allowEmptyAxis = false,
        string frame = "axis-local", string units = "mm") =>
        new { axis, path, sourceSha256, frame, units, allowEmptyAxis };

    private static void Check(OsdTools.SpindleImage image, string axis, byte[] bytes, double offset,
        string status, int snaps)
    {
        double[] pose = [1, 0, 0, offset, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        Assert.Equal(axis, image.Axis);
        Assert.Equal(bytes, image.Bytes);
        Assert.Equal(OsdTools.Hash(bytes), image.Sha256);
        Assert.Equal(pose, image.LocalMatrixRowMajor);
        Assert.Equal(status, image.Status);
        Assert.Equal(snaps, image.SnapCount);
    }

    private static byte[] Osd(double offset, bool empty)
    {
        const int payloadOffset = 234;
        byte[] bytes = new byte[payloadOffset + (empty ? 2 : 94)];
        "+ The CAM: OpenGL stream file (version 2.00)"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(101), 2);
        bytes[105] = 7;
        for (int i = 0; i < 16; i += 5)
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(106 + i * sizeof(double)), 1);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(106 + 12 * sizeof(double)), offset);
        var payload = bytes.AsSpan(payloadOffset);
        if (empty)
        {
            payload[0] = 5;
            return bytes;
        }

        BinaryPrimitives.WriteInt32LittleEndian(payload[1..], 4);
        payload[5] = payload[18] = payload[31] = 3;
        BinaryPrimitives.WriteSingleLittleEndian(payload[19..], 1);
        BinaryPrimitives.WriteSingleLittleEndian(payload[36..], 1);
        payload[44] = 1;
        payload[45] = 8;
        BinaryPrimitives.WriteDoubleLittleEndian(payload[46..], 2);
        BinaryPrimitives.WriteDoubleLittleEndian(payload[70..], 1);
        return bytes;
    }
}
