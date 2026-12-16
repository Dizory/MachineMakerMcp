using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class OsdStandaloneReaderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CountsOriginalGeometryAndAcceptsAnAbsentOrLateMatrix(bool lateMatrix)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("!OpenGL stream file (version 2.00)"u8);
        buffer.Position = 101;
        writer.Write(2);

        Begin(4);
        Vector(2, 0, 0, 1);
        Vector(3, 0, 0, 0);
        Vector(4, 1, 0, 0);
        Vector(3, 1, 0, 0);
        Vector(3, 0, 1, 0);
        Vector(2, 0, 0, 1);
        writer.Write((byte)1);
        Begin(6);
        Vector(3, 0, 0, 0);
        Vector(3, 1, 0, 0);
        Vector(3, 0, 1, 0);
        writer.Write((byte)1);
        Begin(1);
        Vector(3, 0, 0, 0);
        Vector(3, 1, 0, 0);
        writer.Write((byte)1);
        for (int i = 0; i < 2; i++)
        {
            writer.Write((byte)8);
            foreach (double value in new[] { 1.0, 2.0, 3.0, 0.0, 0.0, 1.0 }) writer.Write(value);
        }
        if (lateMatrix)
        {
            writer.Write((byte)7);
            foreach (double value in new[] { 1.0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 10, 20, 30, 1 }) writer.Write(value);
        }

        using var document = JsonDocument.Parse(await MachineTools.ReadOsdBytes(buffer.ToArray(), null, default));
        var mesh = document.RootElement;
        Assert.Equal(2, mesh.GetProperty("version").GetInt32());
        Assert.Equal(6, mesh.GetProperty("vertices").GetInt32());
        Assert.Equal(7, mesh.GetProperty("normals").GetInt32());
        Assert.Equal(2, mesh.GetProperty("groups").GetInt32());
        Assert.Equal(1, mesh.GetProperty("lines").GetInt32());
        Assert.Equal(1, mesh.GetProperty("snaps").GetInt32());
        double[] expected = [1, 0, 0, lateMatrix ? 10 : 0, 0, 1, 0, lateMatrix ? 20 : 0,
            0, 0, 1, lateMatrix ? 30 : 0, 0, 0, 0, 1];
        Assert.Equal(expected, mesh.GetProperty("matrixRowMajor").Deserialize<double[]>());

        void Begin(int mode)
        {
            writer.Write((byte)0);
            writer.Write(mode);
        }

        void Vector(byte opcode, float x, float y, float z)
        {
            writer.Write(opcode);
            writer.Write(x);
            writer.Write(y);
            writer.Write(z);
        }
    }

    [Fact]
    public async Task DistinguishesEmptyStreamsFromCorruptionAndChecksDigestFirst()
    {
        byte[] empty = ServerTests.EmptyOsd();
        byte[]? verified = null;
        var wrongHash = await Assert.ThrowsAsync<McpException>(async () =>
            await MachineTools.ReadOsdBytes(empty, new string('0', 64), default, Capture, verifyMetadata: true));
        Assert.Equal("OSD_DIGEST_MISMATCH", wrongHash.Message);
        Assert.Null(verified);

        var digest = OsdTools.Hash(empty);
        var noGeometry = await Assert.ThrowsAsync<McpException>(async () =>
            await MachineTools.ReadOsdBytes(empty, digest, default, Capture, verifyMetadata: true));
        Assert.StartsWith("OSD_NO_PRIMITIVES:", noGeometry.Message);
        Assert.Equal(empty, verified);

        verified = null;
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await MachineTools.ReadOsdBytes(empty[..^1], null, default, Capture, verifyMetadata: true));
        Assert.Null(verified);

        void Capture(ReadOnlySpan<byte> snapshot) => verified = snapshot.ToArray();
    }
}
