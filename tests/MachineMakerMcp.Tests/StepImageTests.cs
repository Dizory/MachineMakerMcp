using System.Buffers.Binary;

namespace MachineMakerMcp.Tests;

public sealed class StepImageTests
{
    private const int MatrixOpcode = 105 + 65;
    private const int MatrixPayload = MatrixOpcode + 1;
    private const int MatrixEnd = MatrixPayload + 16 * sizeof(double);

    private static double[] Pose() =>
    [
        0, -1, 0, 12.5,
        1,  0, 0, -20.25,
        0,  0, 1, 3.75,
        0,  0, 0, 1
    ];

    [Fact]
    public void PlacesRigidPoseInColumnMajorOrderAndLeavesOtherBytesIntact()
    {
        byte[] original = CreateStream();
        _ = StepGeometry.Measure(original);
        byte[] before = original.ToArray();

        byte[] copy = StepImage.Place(original, Pose());

        Assert.NotSame(original, copy);
        Assert.Equal(before, original);
        Assert.Equal(original[..MatrixPayload], copy[..MatrixPayload]);
        Assert.Equal(original[MatrixEnd..], copy[MatrixEnd..]);
        double[] expected =
        [
             0, 1, 0, 0,
            -1, 0, 0, 0,
             0, 0, 1, 0,
            12.5, -20.25, 3.75, 1
        ];
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], BinaryPrimitives.ReadDoubleLittleEndian(copy.AsSpan(MatrixPayload + i * sizeof(double))));
        StepImage.Verify(original, copy, Pose());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(106)]
    [InlineData(MatrixOpcode)]
    [InlineData(MatrixEnd + 6)]
    public void RejectsChangesOutsideMatrixPayload(int offset)
    {
        byte[] original = CreateStream();
        byte[] copy = StepImage.Place(original, Pose());
        copy[offset] ^= 1;

        Assert.Throws<InvalidDataException>(() => StepImage.Verify(original, copy, Pose()));
    }

    [Fact]
    public void RejectsChangesToMatrixAndLength()
    {
        byte[] original = CreateStream();
        byte[] copy = StepImage.Place(original, Pose());
        copy[MatrixPayload + 12 * sizeof(double)] ^= 1;

        Assert.Throws<InvalidDataException>(() => StepImage.Verify(original, copy, Pose()));
        copy = StepImage.Place(original, Pose());
        Assert.Throws<InvalidDataException>(() => StepImage.Verify(original, copy[..^1], Pose()));
    }

    [Fact]
    public void RejectsMissingDuplicateNonidentityAndTruncatedMatrices()
    {
        byte[] original = CreateStream();
        byte[] missing = [.. original[..MatrixOpcode], .. original[MatrixEnd..]];
        byte[] duplicate = [.. original, .. original[MatrixOpcode..MatrixEnd]];
        byte[] moved = StepImage.Place(original, Pose());
        byte[] truncated = original[..(MatrixEnd - 1)];

        foreach (byte[] invalid in new[] { missing, duplicate, moved, truncated })
        {
            Assert.Throws<InvalidDataException>(() => StepImage.Place(invalid, Pose()));
            Assert.Throws<InvalidDataException>(() => StepImage.Verify(invalid, invalid, Pose()));
        }
    }

    [Fact]
    public void RejectsNonRigidAndNonfinitePoses()
    {
        byte[] original = CreateStream();
        double[] scaled = Pose();
        scaled[10] = 2;
        double[] nonfinite = Pose();
        nonfinite[3] = double.NaN;

        foreach (double[] invalid in new[] { scaled, nonfinite, Array.Empty<double>() })
        {
            Assert.Throws<InvalidDataException>(() => StepImage.Place(original, invalid));
            Assert.Throws<InvalidDataException>(() => StepImage.Verify(original, original, invalid));
        }
    }

    private static byte[] CreateStream()
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        ReadOnlySpan<byte> title = "OpenGL stream file (version 2.00)"u8;
        writer.Write((byte)title.Length);
        writer.Write(title);
        writer.Write(new byte[100 - title.Length]);
        writer.Write(2);

        writer.Write((byte)6);
        // A byte matching the Matrix opcode inside a payload is not a record.
        writer.Write((byte)7);
        writer.Write(new byte[63]);
        writer.Write((byte)7);
        for (int i = 0; i < 16; i++)
            writer.Write(i % 5 == 0 ? 1d : 0d);

        (float X, float Y, float Z)[] points = [(0, 0, 0), (1, 0, 0), (0, 2, 0), (0, 0, 3)];
        writer.Write((byte)0);
        writer.Write(4);
        foreach (int i in new[] { 0, 1, 2, 0, 3, 1, 0, 2, 3, 1, 3, 2 })
        {
            writer.Write((byte)3);
            writer.Write(points[i].X);
            writer.Write(points[i].Y);
            writer.Write(points[i].Z);
        }
        writer.Write((byte)1);
        return buffer.ToArray();
    }
}
