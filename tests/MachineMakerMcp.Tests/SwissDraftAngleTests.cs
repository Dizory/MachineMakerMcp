namespace MachineMakerMcp.Tests;

public sealed class SwissDraftAngleTests
{
    [Fact]
    public void EverySixteenthOfADegreeSurvivesInEitherField()
    {
        for (int step = 0; step <= 90 * 16; step++)
        {
            double degrees = step / 16d;
            Assert.True(SwissWorker.SupportedAngles(degrees, 90 - degrees));
        }
    }

    [Theory]
    [InlineData(0.001953125, 0)]
    [InlineData(89.984375, 0.0625)]
    [InlineData(12.5, 73.75)]
    public void AcceptsExactValuesWithoutSnappingToAGrid(double initial, double design)
    {
        Assert.True(SwissWorker.SupportedAngles(initial, design));
        Assert.True(SwissWorker.SupportedAngles(design, initial));
    }

    [Theory]
    [InlineData(0.1)]            // Rounded by the Single property.
    [InlineData(30.12345)]
    [InlineData(0.0009765625)]  // Exact Single but serialized as zero.
    [InlineData(89.9990234375)] // Exact Single, shortened to 89.99902 in XML.
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1)]
    [InlineData(91)]
    public void RequiresBothInputsToSurviveIndividually(double degrees)
    {
        Assert.False(SwissWorker.SupportedAngles(degrees, 0));
        Assert.False(SwissWorker.SupportedAngles(0, degrees));
        Assert.False(SwissWorker.SupportedAngles(degrees, degrees));
    }
}
