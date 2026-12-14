namespace MachineMakerMcp.Tests;

public sealed class SwissDraftDimensionTests
{
    [Theory]
    [InlineData(0, 0, 0, 10)]
    [InlineData(-4.5, 6.25, -8.75, 23.75)]
    [InlineData(-0.1, 0.2, 0.3, 0.1)]
    [InlineData(-123.456, 987.654, 12.345, 23.456)]
    [InlineData(-0.001, 0.001, 0.001953125, 0.001)]
    public void DimensionsReloadAsDouble(double x, double y, double z, double thickness) =>
        Assert.True(SwissWorker.SupportedDimensions([x, y, z], thickness));

    [Theory]
    [InlineData(0.0009765625)]
    [InlineData(0.000999)]
    [InlineData(89.9990234375)]
    [InlineData(123.456789)]
    [InlineData(10.123456789)]
    [InlineData(double.MaxValue)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void LossInAnyFieldRejectsTheDraft(double value)
    {
        Assert.False(SwissWorker.SupportedDimensions([value, 0, 0], 10));
        Assert.False(SwissWorker.SupportedDimensions([0, -value, 0], 10));
        Assert.False(SwissWorker.SupportedDimensions([0, 0, value], 10));
        Assert.False(SwissWorker.SupportedDimensions([0, 0, 0], value));
    }

    [Fact]
    public void RequireThreeCoordinatesAndPositiveThickness()
    {
        Assert.False(SwissWorker.SupportedDimensions([1, 2], 10));
        Assert.False(SwissWorker.SupportedDimensions([1, 2, 3, 4], 10));
        Assert.False(SwissWorker.SupportedDimensions([1, 2, 3], 0));
        Assert.False(SwissWorker.SupportedDimensions([1, 2, 3], -10));
    }
}
