using System.Buffers.Binary;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class MillingImageTests
{
    static readonly byte[] Header = new byte[105];
    static readonly byte[] Box = [6, .. new byte[64]];
    static readonly byte[] Snap = [8, .. new byte[48]];
    static readonly byte[] Geometry = [0, 4, 0, 0, 0, 3, .. new byte[12], 3, .. new byte[12], 3, .. new byte[12], 1];
    static readonly double[] Identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
    static readonly double[] Pose = [0, -1, 0, 17, 1, 0, 0, -23, 0, 0, 1, 12, 0, 0, 0, 1];

    static byte[] Matrix()
    {
        double[] columns = [0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 1, 0, 17, -23, 12, 1];
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write((byte)7);
        foreach (var value in columns) writer.Write(value);
        return buffer.ToArray();
    }

    [Fact]
    public void AddsOnlyAnIdentityRecordWhenBoxAndMatrixAreBothAbsent()
    {
        byte[] source = [.. Header, .. Geometry, .. Snap];
        using var output = new MemoryStream();
        MillingImage.WriteCopy(output, source);
        var saved = output.ToArray();
        Assert.Equal(source.Length + 129, saved.Length);
        Assert.Equal(7, saved[105]);
        MillingImage.Verify(source, saved, Identity);
        MillingImage.Verify(source, source, Identity);
        Assert.Throws<InvalidDataException>(() => MillingImage.Verify(source, source, Pose));
    }

    [Fact]
    public void PreservesBoxAndHandlesMatrixAtDifferentRecordBoundaries()
    {
        byte[] source = [.. Header, .. Box, .. Geometry, .. Snap];
        byte[] first = [.. Header, .. Matrix(), .. Box, .. Geometry, .. Snap];
        byte[] last = [.. source, .. Matrix()];
        foreach (var data in new[] { source, first, last })
        {
            using var output = new MemoryStream();
            MillingImage.WriteCopy(output, data);
            Assert.Equal(data, output.ToArray());
            MillingImage.Verify(data, first, Pose);
            MillingImage.Verify(data, last, Pose);
        }
    }

    [Fact]
    public void RejectsChangedVertexLostSnapAndDuplicateMatrixEvenIfFinalPoseMatches()
    {
        byte[] source = [.. Header, .. Geometry, .. Snap];
        byte[] saved = [.. source, .. Matrix()];
        byte[] changed = (byte[])saved.Clone();
        BinaryPrimitives.WriteSingleLittleEndian(changed.AsSpan(111), 7);
        byte[][] bad = [changed, [.. Header, .. Geometry, .. Matrix()], [.. saved, .. Matrix()]];
        foreach (var data in bad)
            Assert.Equal("OSD_CONTENT_MISMATCH", Assert.Throws<InvalidDataException>(
                () => MillingImage.Verify(source, data, Pose)).Message);
        Assert.Equal("OSD_MULTIPLE_MATRICES", Assert.Throws<McpException>(
            () => MillingImage.CheckInput(bad[2])).Message);
    }

    [Fact]
    public void AllowsTheExactReadbackLimitIncludingTheInsertedMatrix()
    {
        var source = new byte[StepWorker.ImageLimit];
        const int boundary = StepWorker.ImageLimit - 129;
        source.AsSpan(105).Fill(1);
        for (int i = 105; i + 105 <= boundary; i += 105) source[i] = 10;
        Assert.Equal(source.Length, MillingImage.CheckInput(source.AsSpan(0, boundary)));
        Assert.Equal("OSD_DRAFT_TOO_LARGE", Assert.Throws<McpException>(
            () => MillingImage.CheckInput(source.AsSpan(0, boundary + 1))).Message);
        Matrix().CopyTo(source, boundary);
        Assert.Equal(source.Length, MillingImage.CheckInput(source));
    }

    [Fact]
    public void RejectsWrongOrNonFiniteMatrixAndTruncatedData()
    {
        byte[] source = [.. Header, .. Geometry];
        byte[] saved = [.. source, .. Matrix()];
        Assert.Throws<InvalidDataException>(() => MillingImage.Verify(source, saved, Identity));
        BinaryPrimitives.WriteDoubleLittleEndian(saved.AsSpan(source.Length + 1), double.NaN);
        Assert.Throws<InvalidDataException>(() => MillingImage.Verify(source, saved, Pose));
        Assert.Throws<InvalidDataException>(() => MillingImage.Verify(source, saved[..^1], Pose));
    }
}
