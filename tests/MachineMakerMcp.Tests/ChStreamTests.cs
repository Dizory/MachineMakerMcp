using System.Text;

namespace MachineMakerMcp.Tests;

public class ChStreamTests
{
    [Fact]
    public void ReadsMultipleHullsWithRepeatedMatrixAndMode()
    {
        byte[] data = Stream(writer =>
        {
            WriteDoubles(writer, 1, new double[16]);
            writer.Write((byte)0);
            WriteDoubles(writer, 6, 12.5);
            WriteDoubles(writer, 7, 1, 2, 3);
            WriteIntegers(writer, 8, 0);
            WriteDoubles(writer, 4, -1, -2, -3, 1, 2, 3, double.NaN, double.NegativeInfinity);
            WriteIntegers(writer, 9, 4);
            WriteVertices(writer, 4);
            WriteIntegers(writer, 5, 0, 1, 2);
            WriteIntegers(writer, 5, 0, 2, 3);
            writer.Write((byte)2);

            WriteDoubles(writer, 1, new double[16]);
            writer.Write((byte)0);
            WriteIntegers(writer, 9, 4);
            WriteIntegers(writer, 5, 1, 0, 2);
            WriteVertices(writer, 3);
            writer.Write((byte)2);
        });

        Assert.Equal(new ChStream.Summary(1, 4, 2, 7, 3), ChStream.Read(data, default));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ReadsPresetOutsideHull(int mode)
    {
        byte[] data = Stream(writer =>
        {
            WriteIntegers(writer, 9, mode);
            WriteHull(writer);
        }, title: "CH stream file (version 1.00)");

        Assert.Equal(new ChStream.Summary(1, mode, 1, 3, 1), ChStream.Read(data, default));
    }

    [Fact]
    public void UsesMediumWhenPresetIsAbsent()
    {
        byte[] data = Stream(writer => WriteHull(writer));

        Assert.Equal(new ChStream.Summary(1, 2, 1, 3, 1), ChStream.Read(data, default));
    }

    [Theory]
    [InlineData(28, 1)]
    [InlineData(101, 1)]
    [InlineData(255, 1)]
    [InlineData(39, 0)]
    [InlineData(39, 2)]
    public void RejectsInvalidTitleLengthOrVersion(int titleLength, int version)
    {
        byte[] data = Stream(writer => WriteHull(writer), version: version);
        data[0] = (byte)titleLength;

        Assert.Throws<InvalidDataException>(() => ChStream.Read(data, default));
    }

    [Fact]
    public void RejectsEveryTruncatedPrefix()
    {
        byte[] data = Stream(writer =>
        {
            WriteDoubles(writer, 1, new double[16]);
            WriteIntegers(writer, 9, 0);
            WriteHull(writer);
        });

        for (int length = 0; length < data.Length; length++)
            Assert.Throws<InvalidDataException>(() => ChStream.Read(data.AsSpan(0, length), default));
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0 })]
    [InlineData(new byte[] { 2 })]
    [InlineData(new byte[] { 0, 2 })]
    [InlineData(new byte[] { 0, 0 })]
    public void RejectsMissingOrUnmatchedHullRecords(byte[] commands)
    {
        byte[] data = Stream(writer => writer.Write(commands));

        Assert.Throws<InvalidDataException>(() => ChStream.Read(data, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsHullWithOnlyOneGeometryRecordType(bool verticesOnly)
    {
        byte[] data = Stream(writer =>
        {
            writer.Write((byte)0);
            if (verticesOnly) WriteVertices(writer, 3);
            else WriteIntegers(writer, 5, 0, 1, 2);
            writer.Write((byte)2);
        });

        Assert.Throws<InvalidDataException>(() => ChStream.Read(data, default));
    }

    [Fact]
    public void RejectsUnknownTrailingOpcode()
    {
        byte[] data = Stream(writer =>
        {
            WriteHull(writer);
            writer.Write((byte)255);
        });

        Assert.Throws<InvalidDataException>(() => ChStream.Read(data, default));
    }

    [Theory]
    [InlineData(3, 24)]
    [InlineData(4, 64)]
    [InlineData(5, 12)]
    [InlineData(6, 8)]
    [InlineData(7, 24)]
    [InlineData(8, 4)]
    public void RejectsHullRecordAfterEnd(byte opcode, int size)
    {
        byte[] data = Stream(writer =>
        {
            WriteHull(writer);
            writer.Write(opcode);
            writer.Write(new byte[size]);
        });

        Assert.Throws<InvalidDataException>(() => ChStream.Read(data, default));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void RejectsRepeatedTriangleIndex(int index)
    {
        byte[] data = Stream(writer => WriteHull(writer, lastIndex: index));
        Assert.Throws<InvalidDataException>(() => ChStream.Read(data, default));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(int.MaxValue)]
    public void RejectsIndicesOutsideCurrentHull(int index)
    {
        byte[] data = Stream(writer =>
        {
            WriteHull(writer, vertices: 4, lastIndex: 3);
            WriteHull(writer, lastIndex: index);
        });

        Assert.Throws<InvalidDataException>(() => ChStream.Read(data, default));
    }

    [Theory]
    [InlineData(1, 16, 15, double.NaN)]
    [InlineData(3, 3, 1, double.PositiveInfinity)]
    [InlineData(4, 8, 5, double.NegativeInfinity)]
    [InlineData(6, 1, 0, double.PositiveInfinity)]
    [InlineData(7, 3, 2, double.NaN)]
    public void RejectsNonfiniteKnownFields(byte opcode, int count, int component, double value)
    {
        byte[] data = Stream(writer =>
        {
            writer.Write((byte)0);
            var values = new double[count];
            values[component] = value;
            WriteDoubles(writer, opcode, values);
            WriteVertices(writer, 3);
            WriteIntegers(writer, 5, 0, 1, 2);
            writer.Write((byte)2);
        });

        Assert.Throws<InvalidDataException>(() => ChStream.Read(data, default));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    public void RejectsPresetOutsideSupportedRange(int mode)
    {
        byte[] data = Stream(writer =>
        {
            WriteIntegers(writer, 9, mode);
            WriteHull(writer);
        });

        Assert.Throws<InvalidDataException>(() => ChStream.Read(data, default));
    }

    [Fact]
    public void HonorsCancellationBeforeReading()
    {
        byte[] data = Stream(writer => WriteHull(writer));
        using var source = new CancellationTokenSource();
        source.Cancel();

        var exception = Assert.Throws<OperationCanceledException>(() => ChStream.Read(data, source.Token));

        Assert.Equal(source.Token, exception.CancellationToken);
    }

    private static byte[] Stream(Action<BinaryWriter> records,
        string title = "SprutCAM: CH stream file (version 1.00)", int version = 1)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        byte[] titleBytes = Encoding.ASCII.GetBytes(title);
        writer.Write((byte)titleBytes.Length);
        writer.Write(titleBytes);
        writer.Write(new byte[100 - titleBytes.Length]);
        writer.Write(version);
        records(writer);
        return stream.ToArray();
    }

    private static void WriteHull(BinaryWriter writer, int vertices = 3, int lastIndex = 2)
    {
        writer.Write((byte)0);
        WriteVertices(writer, vertices);
        WriteIntegers(writer, 5, 0, 1, lastIndex);
        writer.Write((byte)2);
    }

    private static void WriteVertices(BinaryWriter writer, int count)
    {
        for (int i = 0; i < count; i++)
            WriteDoubles(writer, 3, i == 1 ? 1 : 0, i == 2 ? 1 : 0, i == 3 ? 1 : 0);
    }

    private static void WriteDoubles(BinaryWriter writer, byte opcode, params double[] values)
    {
        writer.Write(opcode);
        foreach (double value in values) writer.Write(value);
    }

    private static void WriteIntegers(BinaryWriter writer, byte opcode, params int[] values)
    {
        writer.Write(opcode);
        foreach (int value in values) writer.Write(value);
    }
}
