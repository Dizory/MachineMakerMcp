using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissHeadAngleInputTests
{
    [Fact]
    public async Task RejectsSingleAngleTogetherWithAngleArray() =>
        await AssertInputError("SWISS_HEAD_ANGLES", [45], swissHeadDeg: 0);

    [Fact]
    public async Task RejectsEmptyAngleArray() =>
        await AssertInputError("SWISS_HEAD_ANGLES", []);

    [Fact]
    public async Task RejectsMoreThanFourAngles() =>
        await AssertInputError("SWISS_HEAD_ANGLES", [0, 15, 30, 45, 90]);

    [Fact]
    public async Task RejectsDuplicateAngles() =>
        await AssertInputError("SWISS_HEAD_ANGLES", [45, 90, 45]);

    [Fact]
    public async Task TreatsPositiveAndNegativeZeroAsDuplicateAngles() =>
        await AssertInputError("SWISS_HEAD_ANGLES", [0, BitConverter.Int64BitsToDouble(long.MinValue)]);

    [Theory]
    [InlineData(-1.0)]
    [InlineData(91.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public async Task RejectsAngleOutsideContactRange(double angle) =>
        await AssertInputError("SWISS_CONTACT_RANGE", [45, angle]);

    private static async Task AssertInputError(string code, double[] angles, double? swissHeadDeg = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"missing-machine-{Guid.NewGuid():N}.xml");
        var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.AuditMachineFiles(
            path, new string('0', 64), ["AxisX1", "AxisB"], swissHeadDeg: swissHeadDeg,
            swissHeadAnglesDeg: angles));

        Assert.Equal(code, error.Message);
    }
}
