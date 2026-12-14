using System.Buffers.Binary;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class StepFacetImageTests
{
    private const int FirstNormal = 239;
    private const int VectorCommandSize = 13;

    [Fact]
    public void EncodeMatchesIdentityTetrahedronBytes()
    {
        double[] a = [1, 2, 3];
        double[] b = [6.25, 2, 3];
        double[] c = [1, 8, 3];
        double[] d = [1, 2, 10.5];
        var part = Part(
            new(54, [10, 30, 20], [a, c, b]),
            new(51, [10, 20, 40], [a, b, d]),
            new(53, [10, 40, 30], [a, d, c]),
            new(52, [20, 30, 40], [b, c, d]));

        // SLIDE tetrahedron from verify_base_points.py with an identity matrix.
        var expected = Convert.FromHexString(
            "214f70656e474c2073747265616d2066696c65202876657273696f6e20322e3030290000000000000000000000000000" +
            "000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000" +
            "00000000000200000007000000000000f03f000000000000000000000000000000000000000000000000000000000000" +
            "0000000000000000f03f0000000000000000000000000000000000000000000000000000000000000000000000000000" +
            "f03f0000000000000000000000000000000000000000000000000000000000000000000000000000f03f000400000002" +
            "0000000000000000000080bf030000803f0000004000004040030000803f0000004100004040030000c8400000004000" +
            "0040400200000000000080bf00000000030000803f0000004000004040030000c8400000004000004040030000803f00" +
            "0000400000284102000080bf0000000000000000030000803f0000004000004040030000803f00000040000028410300" +
            "00803f00000041000040400228742a3fa325153f9ea2ee3e030000c8400000004000004040030000803f000000410000" +
            "4040030000803f000000400000284101");

        Assert.Equal(expected, StepFacetImage.Encode(part, CancellationToken.None));
    }

    [Fact]
    public void EncodeUsesRoundedVerticesForTheNormalAndWritesPositiveZero()
    {
        var negativeZero = BitConverter.Int64BitsToDouble(long.MinValue);
        var part = Triangle([negativeZero, 0, 1024], [1, negativeZero, 1024], [0, 1, 1024.00005]);

        var image = StepFacetImage.Encode(part, CancellationToken.None);

        Assert.Equal(0, ReadComponentBits(image, FirstNormal, 0));
        Assert.Equal(0, ReadComponentBits(image, FirstNormal, 1));
        Assert.Equal(BitConverter.SingleToInt32Bits(1), ReadComponentBits(image, FirstNormal, 2));
        Assert.Equal(0, ReadComponentBits(image, FirstNormal + VectorCommandSize, 0));
        Assert.Equal(0, ReadComponentBits(image, FirstNormal + 2 * VectorCommandSize, 1));
        Assert.Equal(BitConverter.SingleToInt32Bits(1024),
            ReadComponentBits(image, FirstNormal + 3 * VectorCommandSize, 2));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.MaxValue)]
    [InlineData(65536.002)]
    public void EncodeRejectsNonfiniteCoordinatesAndExcessiveRounding(double x)
    {
        RejectPrecision(Triangle([x, 0, 0], [65544, 0, 0], [65536, 1, 0]));
    }

    [Fact]
    public void EncodeRejectsTriangleThatCollapsesWhenRounded()
    {
        RejectPrecision(Triangle([8192, 0, 0], [8192.0002, 0, 0], [8192, 1, 0]));
    }

    [Fact]
    public void EncodeRejectsTriangleThatBecomesNearlyCollinearWhenRounded()
    {
        RejectPrecision(Triangle([8192, 0, 0], [8192.0002, -1e-13, 0], [8193, 1, 0]));
    }

    [Fact]
    public void EncodeRejectsTriangleWhoseWindingReversesWhenRounded()
    {
        RejectPrecision(Triangle([8192, 0, 0], [8193, 1, 0], [8194.0003, 2.0002, 0]));
    }

    [Fact]
    public void EncodeRejectsTriangleWhoseNormalRotatesTooFarWhenRounded()
    {
        RejectPrecision(Triangle([0, 0, 1024], [1, 0, 1024], [0, 0.01, 1024.00005]));
    }

    [Fact]
    public void EncodeHonorsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var part = Triangle([0, 0, 0], [1, 0, 0], [0, 1, 0]);

        Assert.Throws<OperationCanceledException>(() => StepFacetImage.Encode(part, cancellation.Token));
    }

    private static void RejectPrecision(StepFacets.Part part)
    {
        var error = Assert.Throws<McpException>(() => StepFacetImage.Encode(part, CancellationToken.None));

        Assert.Equal("STEP_FACET_PRECISION", error.Message);
    }

    private static int ReadComponentBits(byte[] image, int commandOffset, int component) =>
        BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(commandOffset + 1 + component * sizeof(float)));

    private static StepFacets.Part Triangle(double[] a, double[] b, double[] c) =>
        Part(new StepFacets.Triangle(51, [10, 20, 30], [a, b, c]));

    private static StepFacets.Part Part(params StepFacets.Triangle[] triangles) => new([81, 82], 12, 100, triangles);
}
