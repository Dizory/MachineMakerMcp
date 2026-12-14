using System.Buffers.Binary;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class SwissGroupedImageTests
{
    private const int Box = 105;
    private const int Matrix = 170;
    private const int Shade = 299;
    private const int Surface = 301;
    private const int WireV19 = 528;
    private const int WireV20 = 2034;

    [Theory]
    [InlineData(false, 536, 769, WireV19)]
    [InlineData(true, 3587, 6871, WireV20)]
    public void UnionsBoundsAndPreservesOrderedSurfaceAndLineRecords(
        bool v20, int inputLength, int outputLength, int wire)
    {
        var first = Image(v20, 1, [1, -8, 3, 5, 6, 12]);
        var second = Image(v20, 2, [-4, -5, -2, 8, 7, 10]);
        var firstBefore = first.ToArray();
        var secondBefore = second.ToArray();
        Assert.Equal(inputLength, first.Length);
        Assert.Equal(inputLength, second.Length);

        var result = SwissGroupedImage.Combine(first, second);

        Assert.Equal(outputLength, result.Length);
        byte[] expected =
        [
            .. firstBefore[..(Box + 1)],
            .. Doubles([-4, -8, -2, 8, 7, 12]),
            .. firstBefore[(Box + 49)..Surface],
            .. firstBefore[Surface..wire],
            .. secondBefore[Surface..wire],
            5, 0,
            .. firstBefore[(wire + 2)..],
            .. secondBefore[(wire + 2)..]
        ];
        Assert.Equal(expected, result);
        Assert.Equal(firstBefore, first);
        Assert.Equal(secondBefore, second);
    }

    [Theory]
    [InlineData(101, 1)]              // OSD version
    [InlineData(Box, 7)]              // Box record
    [InlineData(Matrix, 6)]           // Matrix record
    [InlineData(Shade + 1, 0)]        // Surface marker
    [InlineData(Surface + 14, 6)]     // Surface mode
    [InlineData(Surface + 31, 2)]     // First triangle vertex
    [InlineData(WireV19 + 1, 1)]      // Line marker
    [InlineData(WireV19 + 3, 3)]      // Line mode
    [InlineData(535, 0)]             // Final End
    public void RejectsWrongRecordStructure(int offset, byte value)
    {
        var first = Image(false);
        var second = Image(false);
        second[offset] = value;

        Reject(first, second);
    }

    [Fact]
    public void RejectsTruncatedAndTrailingRecordsAndDifferentProfiles()
    {
        var first = Image(false);
        var second = Image(false);

        Reject(first[..^1], second);
        Reject(first, [.. second, 1]);
        Reject(first, Image(true));
    }

    [Theory]
    [InlineData(12, 0x4045000000000000L)] // Translation = 42
    [InlineData(1, long.MinValue)]        // Negative zero
    public void RejectsAnyMatrixByteDifference(int element, long bits)
    {
        var first = Image(false);
        var second = Image(false);
        BinaryPrimitives.WriteInt64LittleEndian(second.AsSpan(Matrix + 1 + element * 8), bits);

        Reject(first, second);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(9.0)]
    public void RejectsNonFiniteOrInvertedBox(double minX)
    {
        Reject(Image(false), Image(false, bounds: [minX, -5, -2, 8, 7, 10]));
    }

    private static void Reject(byte[] first, byte[] second)
    {
        var error = Assert.Throws<McpException>(() => SwissGroupedImage.Combine(first, second));
        Assert.Equal("SWISS_DRAFT_PROFILE", error.Message);
    }

    private static byte[] Image(bool v20, int seed = 1, double[]? bounds = null)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("+ The CAM: OpenGL stream file (version 2.00)"u8);
        buffer.Position = 101;
        writer.Write(2);
        writer.Write((byte)6);
        writer.Write(Doubles(bounds ?? [-4, -5, -2, 8, 7, 10]));
        writer.Write(Doubles([seed, -seed]));
        writer.Write((byte)7);
        for (int i = 0; i < 16; i++)
            writer.Write(i % 5 == 0 ? 1.0 : 0.0);
        writer.Write(new byte[] { 5, 1 });
        WriteVector(writer, 4, seed / 4f, 0.5f, 1);

        if (v20)
        {
            for (int face = 0; face < 4; face++)
            {
                Begin(writer, 6);
                for (int vertex = 0; vertex < 6; vertex++)
                {
                    WriteVector(writer, 2, 0, 0, 1);
                    WriteVector(writer, 3, seed + vertex % 3, vertex % 2, face + 3);
                }
                writer.Write((byte)1);
                WriteSnaps(writer, seed, face);
            }
            writer.Write(new byte[] { 5, 0 });
            WriteVector(writer, 4, 0, seed / 4f, 1);
            for (int edge = 0; edge < 4; edge++)
            {
                if (edge > 0)
                {
                    WriteVector(writer, 4, 1, 0, seed / 4f);
                    WriteVector(writer, 4, seed / 4f, 0, 1);
                }
                Begin(writer, 3);
                for (int vertex = 0; vertex < 7; vertex++)
                    WriteVector(writer, 3, seed + vertex % 3, vertex % 2, edge + 3);
                writer.Write((byte)1);
                WriteSnaps(writer, seed, edge);
            }
        }
        else
        {
            Begin(writer, 4);
            for (int triangle = 0; triangle < 4; triangle++)
            {
                WriteVector(writer, 2, 0, 0, 1);
                WriteVector(writer, 3, seed, 0, triangle + 3);
                WriteVector(writer, 3, seed + 1, 0, triangle + 3);
                WriteVector(writer, 3, seed, 1, triangle + 3);
            }
            writer.Write(new byte[] { 1, 5, 0 });
            Begin(writer, 2);
            writer.Write((byte)1);
        }
        return buffer.ToArray();
    }

    private static void Begin(BinaryWriter writer, int mode)
    {
        writer.Write((byte)0);
        writer.Write(mode);
    }

    private static void WriteVector(BinaryWriter writer, byte code, float x, float y, float z)
    {
        writer.Write(code);
        writer.Write(x);
        writer.Write(y);
        writer.Write(z);
    }

    private static void WriteSnaps(BinaryWriter writer, int seed, int part)
    {
        for (int line = 0; line < 3; line++)
        {
            writer.Write((byte)9);
            writer.Write(Doubles([seed, line, part + 3, seed + 1, line, part + 3, 0, 0, 1]));
        }
        writer.Write((byte)8);
        writer.Write(Doubles([seed, 0, part + 3, 0, 0, 1]));
    }

    private static byte[] Doubles(double[] values)
    {
        var bytes = new byte[values.Length * sizeof(double)];
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(i * sizeof(double)), values[i]);
        return bytes;
    }
}
