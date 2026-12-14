using System.Buffers.Binary;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class OsdRigidTests
{
    private static readonly double[] Identity =
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ComposesDeltaOnLeftAndPreservesLocalRecords(bool box)
    {
        double[] sourceMatrix =
        [
            1, 0, 0, 2,
            0, 0, -1, 3,
            0, 1, 0, 4,
            0, 0, 0, 1
        ];
        double[] delta =
        [
            0, -1, 0, 10,
            1, 0, 0, 20,
            0, 0, 1, 30,
            0, 0, 0, 1
        ];
        double[] expected =
        [
            0, 0, 1, 7,
            1, 0, 0, 22,
            0, 1, 0, 34,
            0, 0, 0, 1
        ];
        byte[] snap = Point(1);
        byte[] source = Osd(sourceMatrix, box, [.. Primitive(4), .. snap, .. snap]);
        byte[] original = [.. source];

        byte[] result = OsdRigid.Apply(source, delta, default);

        Assert.NotSame(source, result);
        Assert.Equal(original, source);
        var before = OsdExchange.Read(source, default, out int sourceOffset);
        var after = OsdExchange.Read(result, default, out int resultOffset);
        Assert.Equal(box ? 170 : 105, resultOffset);
        Assert.Equal(expected, after.matrixRowMajor);
        Assert.Equal(source[..(sourceOffset + 1)], result[..(resultOffset + 1)]);
        Assert.Equal(source[(sourceOffset + 129)..], result[(resultOffset + 129)..]);
        var beforeSnaps = OsdSnaps.Scan(source, sourceOffset, before, default);
        var afterSnaps = OsdSnaps.Scan(result, resultOffset, after, default);
        Assert.Equal(2, afterSnaps.Points);
        Assert.NotNull(beforeSnaps.RawSha256);
        Assert.Equal(beforeSnaps.RawSha256, afterSnaps.RawSha256);
        Assert.NotNull(afterSnaps.PlacedSha256);
        Assert.NotEqual(beforeSnaps.PlacedSha256, afterSnaps.PlacedSha256);
    }

    [Fact]
    public void IdentityReturnsSeparateCopyAndKeepsSignedZeros()
    {
        double[] matrix = [.. Identity];
        matrix[1] = -0d;
        matrix[3] = -0d;
        matrix[12] = -0d;
        double[] delta = [.. Identity];
        delta[13] = -0d;
        byte[] source = Osd(matrix, box: false, [5, 0]);

        byte[] result = OsdRigid.Apply(source, delta, default);

        Assert.NotSame(source, result);
        Assert.Equal(source, result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpdatesStreamsWithOnlyLinesOrMetadata(bool lines)
    {
        byte[] source = Osd(Identity, box: false, lines ? Primitive(1) : [5, 0]);
        double[] moved = [.. Identity];
        moved[3] = 7;

        var after = OsdExchange.Read(OsdRigid.Apply(source, moved, default), default, out _);

        Assert.Equal(moved, after.matrixRowMajor);
        Assert.Equal(0, after.surfaceVertices);
        Assert.Equal(!lines, after.metadataOnly);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public void RejectsReflectionsAndScales(double scale)
    {
        double[] invalid = [.. Identity];
        invalid[0] = scale;
        AssertError("OSD_DELTA_MATRIX", Osd(Identity, box: false, []), invalid);
        AssertError("OSD_SOURCE_MATRIX", Osd(invalid, box: false, []), Identity);
    }

    [Fact]
    public void RejectsMatrixOverflowAndProductsOutsideRigidTolerance()
    {
        double[] overflow = [.. Identity];
        overflow[3] = double.MaxValue;
        AssertError("OSD_RESULT_MATRIX", Osd(overflow, box: false, []), overflow);

        double[] nearRigid = [.. Identity];
        nearRigid[0] = 1 + 4e-10;
        Assert.True(AssemblyTools.IsRigid(nearRigid));
        AssertError("OSD_RESULT_MATRIX", Osd(nearRigid, box: false, []), nearRigid);
    }

    [Fact]
    public void RejectsSnapOverflowBeforeOrAfterPlacement()
    {
        byte[] payload = [.. Primitive(1), .. Point(double.MaxValue)];
        double[] offset = [.. Identity];
        offset[3] = double.MaxValue;
        AssertError("OSD_SNAP_OVERFLOW", Osd(Identity, box: false, payload), offset);

        double[] undo = [.. Identity];
        undo[3] = -double.MaxValue;
        AssertError("OSD_SNAP_OVERFLOW", Osd(offset, box: false, payload), undo);
    }

    [Fact]
    public void RejectsTruncatedRecordsAndHonorsCancellation()
    {
        byte[] source = Osd(Identity, box: true, [5, 0]);
        Assert.Throws<InvalidDataException>(() => OsdRigid.Apply(source[..^1], Identity, default));
        Assert.Throws<OperationCanceledException>(() => OsdRigid.Apply(source, Identity, new CancellationToken(true)));
    }

    private static void AssertError(string code, byte[] source, double[] delta)
    {
        byte[] original = [.. source];
        Assert.Equal(code, Assert.Throws<McpException>(() => OsdRigid.Apply(source, delta, default)).Message);
        Assert.Equal(original, source);
    }

    private static byte[] Osd(double[] matrix, bool box, byte[] payload)
    {
        int matrixOffset = box ? 170 : 105;
        byte[] bytes = new byte[matrixOffset + 129 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(101), 2);
        if (box)
        {
            "+SprutCAM: OpenGL stream file (version 2.00)"u8.CopyTo(bytes);
            bytes[105] = 6;
            bytes.AsSpan(154, 16).Fill(0xff);
        }
        else
        {
            ReadOnlySpan<byte> title = "OpenGL stream file (version 2.00)"u8;
            bytes[0] = (byte)title.Length;
            title.CopyTo(bytes.AsSpan(1));
        }
        bytes[matrixOffset] = 7;
        for (int col = 0; col < 4; col++)
        for (int row = 0; row < 4; row++)
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(matrixOffset + 1 + 8 * (4 * col + row)),
                matrix[4 * row + col]);
        payload.CopyTo(bytes, matrixOffset + 129);
        return bytes;
    }

    private static byte[] Primitive(int mode)
    {
        int count = mode == 1 ? 2 : 3;
        byte[] bytes = new byte[5 + 13 * count + 1];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), mode);
        for (int i = 0; i < count; i++)
        {
            int offset = 5 + 13 * i;
            bytes[offset] = 3;
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 1), i);
        }
        bytes[^1] = 1;
        return bytes;
    }

    private static byte[] Point(double x)
    {
        byte[] bytes = new byte[49];
        bytes[0] = 8;
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(1), x);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(25), 1);
        return bytes;
    }
}
