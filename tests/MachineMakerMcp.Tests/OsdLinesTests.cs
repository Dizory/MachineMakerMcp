using System.Buffers.Binary;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class OsdLinesTests
{
    static byte[] Header()
    {
        byte[] bytes = new byte[105];
        var title = "OpenGL stream file (version 2.00)"u8;
        bytes[0] = (byte)title.Length;
        title.CopyTo(bytes.AsSpan(1));
        bytes[101] = 2;
        return bytes;
    }

    static byte[] Point(float x)
    {
        byte[] bytes = new byte[13];
        bytes[0] = 3;
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(1), x);
        return bytes;
    }

    [Theory]
    [InlineData(1, 1, 1, 0)]
    [InlineData(2, 3, 0, 1)]
    [InlineData(3, 2, 0, 0)]
    public async Task CountsPerBlockAndIncludesUnpairedVertexInBounds(byte mode, int segments, int residue, int zeros)
    {
        var dir = Directory.CreateTempSubdirectory("mm-lines-");
        try
        {
            var path = Path.Combine(dir.FullName, "lines.osd");
            byte[] data = [.. Header(), 0, 1, 0, 0, 0, 1, 0, mode, 0, 0, 0,
                .. Point(0), .. Point(2), .. Point(mode == 2 ? 0 : 7), 1, 9, .. new byte[72]];
            await File.WriteAllBytesAsync(path, data);
            using var doc = JsonDocument.Parse(await MachineTools.InspectOsdLines(path, default));
            var root = doc.RootElement;
            Assert.Equal(2, root.GetProperty("blocks").GetInt32());
            Assert.Equal(1, root.GetProperty("snapLineRecords").GetInt32());
            Assert.Equal(1, root.GetProperty("emptyBlocks").GetInt32());
            Assert.Equal(segments, root.GetProperty("segments").GetInt32());
            Assert.Equal(residue, root.GetProperty("unpairedVertices").GetInt32());
            Assert.Equal(zeros, root.GetProperty("coincident").GetInt32());
            Assert.Equal(mode == 2 ? 2 : 7, root.GetProperty("bounds").GetProperty("extent")[0].GetInt32());
            Assert.Equal(data, await File.ReadAllBytesAsync(path));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task WidenBeforeMeasuringSpan()
    {
        var dir = Directory.CreateTempSubdirectory("mm-span-");
        try
        {
            var path = Path.Combine(dir.FullName, "extreme.osd");
            await File.WriteAllBytesAsync(path, [.. Header(), 0, 1, 0, 0, 0, .. Point(float.MinValue),
                .. Point(float.MaxValue), 1]);
            using var doc = JsonDocument.Parse(await MachineTools.InspectOsdLines(path, default));
            Assert.Equal(2d * float.MaxValue, doc.RootElement.GetProperty("bounds").GetProperty("extent")[0].GetDouble());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task RejectsInvalidStreamsAndRecoversForMetadata()
    {
        var dir = Directory.CreateTempSubdirectory("mm-invalid-");
        try
        {
            var path = Path.Combine(dir.FullName, "case.osd");
            byte[] header = Header();
            byte[] begin = [0, 1, 0, 0, 0];
            byte[][] cases = [[], header, [.. header, 9], [.. header, .. begin], [.. header, .. begin, 1, 1],
                [.. header, .. begin, .. Point(float.NaN), 1], [.. header, .. Point(1), .. begin, 1]];
            foreach (var data in cases)
            {
                await File.WriteAllBytesAsync(path, data);
                var error = await Assert.ThrowsAsync<McpException>(() => MachineTools.InspectOsdLines(path, default));
                Assert.Equal("OSD_INVALID", error.Message);
            }
            await File.WriteAllBytesAsync(path, [.. header, 5, 1]);
            using var doc = JsonDocument.Parse(await MachineTools.InspectOsdLines(path, default));
            Assert.True(doc.RootElement.GetProperty("metadataOnly").GetBoolean());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("bounds").ValueKind);
            await Assert.ThrowsAsync<ArgumentException>(() => MachineTools.InspectOsdLines("case.osd", default));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                MachineTools.InspectOsdLines(path, new CancellationToken(true)));
        }
        finally { dir.Delete(true); }
    }
}
