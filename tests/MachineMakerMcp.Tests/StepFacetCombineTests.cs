namespace MachineMakerMcp.Tests;

public sealed class StepFacetCombineTests
{
    private const int MatrixCommand = 105;
    private const int MatrixData = MatrixCommand + 1;
    private const int BeginCommand = MatrixData + 16 * sizeof(double);
    private const int PrimitiveMode = BeginCommand + 1;
    private const int FirstNormal = PrimitiveMode + sizeof(int);
    private const int VectorSize = 1 + 3 * sizeof(float);
    private const int TriangleSize = 4 * VectorSize;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CombineMatchesOnePosedImageInInputOrder(bool multiple)
    {
        var first = Triangle(2);
        var second = Triangle(11, vertical: true);
        byte[][] images = multiple ? [Encode(first), Encode(second)] : [Encode(first)];
        var originalImages = images.Select(image => image.ToArray()).ToArray();
        double[] pose = [
            0, -1, 0, 12.5,
            1,  0, 0, -3,
            0,  0, 1, 7,
            0,  0, 0, 1
        ];
        var originalPose = pose.ToArray();
        byte[] expected = StepImage.Place(multiple ? Encode(first, second) : Encode(first), originalPose);

        byte[] combined = StepFacetImage.Combine(images, pose, CancellationToken.None);

        Assert.Equal(expected, combined);
        for (int i = 0; i < originalImages.Length; i++)
            Assert.Equal(originalImages[i], images[i]);
        Assert.Equal(originalPose, pose);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(101, 3)]
    [InlineData(MatrixCommand, 0)]
    [InlineData(MatrixData + 6, 0)]
    [InlineData(BeginCommand, 1)]
    [InlineData(PrimitiveMode, 5)]
    [InlineData(FirstNormal, 3)]
    [InlineData(FirstNormal + VectorSize, 2)]
    [InlineData(FirstNormal + TriangleSize, 0)]
    public void CombineRejectsIncompatibleOrMalformedImage(int offset, byte value)
    {
        var first = Encode(Triangle(2));
        var second = Encode(Triangle(11));
        second[offset] = value;

        Assert.Throws<InvalidDataException>(() =>
            StepFacetImage.Combine([first, second], Identity(), CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CombineRequiresEndOfStreamImmediatelyAfterTriangles(bool hasTrailingByte)
    {
        var image = Encode(Triangle(2));
        byte[] malformed = hasTrailingByte ? [.. image, 0] : image[..^1];

        Assert.Throws<InvalidDataException>(() =>
            StepFacetImage.Combine([malformed], Identity(), CancellationToken.None));
    }

    [Fact]
    public void CombineLimitsTheTotalTo4096Triangles()
    {
        var triangle = Triangle(2);
        var half = Encode(Enumerable.Repeat(triangle, 2048).ToArray());
        var one = Encode(triangle);

        byte[] combined = StepFacetImage.Combine([half, half], Identity(), CancellationToken.None);

        Assert.Equal(FirstNormal + 4096 * TriangleSize + 1, combined.Length);
        Assert.Throws<InvalidDataException>(() =>
            StepFacetImage.Combine([half, half, one], Identity(), CancellationToken.None));
    }

    [Fact]
    public void CombineRejectsEmptyInput()
    {
        Assert.Throws<InvalidDataException>(() =>
            StepFacetImage.Combine([], Identity(), CancellationToken.None));
    }

    [Fact]
    public void CombineHonorsCancellation()
    {
        var image = Encode(Triangle(2));

        Assert.Throws<OperationCanceledException>(() =>
            StepFacetImage.Combine([image], Identity(), new CancellationToken(canceled: true)));
    }

    private static double[] Identity() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    private static byte[] Encode(params StepFacets.Triangle[] triangles) =>
        StepFacetImage.Encode(new StepFacets.Part([81, 82], 12, 100, triangles), CancellationToken.None);

    private static StepFacets.Triangle Triangle(int x, bool vertical = false) =>
        new(51, [10, 20, 30], [[x, 0, 0], [x + 1, 0, 0], vertical ? [x, 0, 1] : [x, 1, 0]]);
}
