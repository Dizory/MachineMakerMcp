namespace MachineMakerMcp.Tests;

public sealed class SwissLinearLimitWorkerErrorTests
{
    [Theory]
    [InlineData("SWISS_LINEAR_LIMITS_CONNECTION", true)]
    [InlineData("SWISS_LINEAR_LIMITS_READBACK", true)]
    [InlineData("SWISS_LINEAR_LIMITS_INVALID", false)]
    [InlineData("SWISS_LINEAR_LIMITS_PRECISION", false)]
    [InlineData("SWISS_LINEAR_LIMITS_CONNECTION: X1", false)]
    [InlineData("SWISS_LINEAR_LIMITS_READBACK\nDiagnostic detail", false)]
    [InlineData("Unexpected worker message", false)]
    public void AllowsOnlyTheTwoNativeTravelCodesAcrossTheWorkerBoundary(string message, bool allowed) =>
        Assert.Equal(allowed, SwissLinearLimits.IsWorkerError(message));
}
