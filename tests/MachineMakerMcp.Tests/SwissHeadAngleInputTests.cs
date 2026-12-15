using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissHeadAngleInputTests
{
    [Theory]
    [InlineData(0, 0d, "SWISS_SNAP_LIMIT")]
    [InlineData(33, 45d, "SWISS_SNAP_LIMIT")]
    [InlineData(8, null, "SWISS_HEAD_ANGLE_REQUIRED")]
    public async Task ValidatesSwissSnapLimitBeforeOpeningFiles(int limit, double? angle, string expected)
    {
        var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.AuditMachineFiles(
            "", new string('0', 64), ["AxisX1", "AxisB"], swissHeadDeg: angle, swissSnapLimit: limit));
        Assert.Equal(expected, error.Message);
    }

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

        var imagesError = await Assert.ThrowsAsync<McpException>(() => OsdTools.CreateSwissOsdImages(
            "", new string('0', 64), default, default, default, checkSeparation: swissHeadDeg != null,
            swissHeadAnglesDeg: angles));
        Assert.Equal(code, imagesError.Message);
    }
}
