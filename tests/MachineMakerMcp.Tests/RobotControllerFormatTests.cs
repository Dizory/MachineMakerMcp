using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class RobotControllerFormatTests
{
    [Fact]
    public void AbbSerialConfdataDerivesCfxAndRestoresQuarterTurnAxes()
    {
        using var encoded = JsonDocument.Parse(RobotControllerFormats.ConvertRobotControllerConfiguration(
            format: "abbRapidConfdata", anglesDeg: [-450, 0, 0, 450, -10, -1],
            abbSerialGeometry: new(true, false)));
        var configuration = encoded.RootElement.GetProperty("configuration");
        Assert.Equal(new[] { -5, 5, -1, 5 }, configuration.Deserialize<int[]>());
        using var decoded = JsonDocument.Parse(RobotControllerFormats.ConvertRobotControllerConfiguration(
            configuration, principalAnglesDeg: encoded.RootElement.GetProperty("principalAnglesDeg").Deserialize<double[]>()));
        Assert.Equal("abbRapidConfdata", decoded.RootElement.GetProperty("format").GetString());
        Assert.Equal(new double?[] { -450, null, null, 450, null, -1 },
            decoded.RootElement.GetProperty("anglesDeg").Deserialize<double?[]>());
    }

    [Fact]
    public void KukaDetectsStatusAndTurnAndLearnsStatusForObservedBranches()
    {
        var flips = new RobotControllerConfigurationCodec.Flips(true, false, false);
        var configuration = JsonSerializer.SerializeToElement(new { S = 6, T = 19 });
        using var profile = JsonDocument.Parse(RobotControllerFormats.FitRobotControllerConfiguration([new(configuration, flips)]));
        var branches = profile.RootElement.GetProperty("branches").Deserialize<RobotControllerFormats.Branch[]>(JsonSerializerOptions.Web);
        using var encoded = JsonDocument.Parse(RobotControllerFormats.ConvertRobotControllerConfiguration(
            format: "kukaKss83StatusTurn", flips: flips, branches: branches, anglesDeg: [-1, -361, 0, 1, -2, 0]));
        Assert.Equal(19, encoded.RootElement.GetProperty("configuration").GetProperty("T").GetInt32());
        using var decoded = JsonDocument.Parse(RobotControllerFormats.ConvertRobotControllerConfiguration(
            encoded.RootElement.GetProperty("configuration"), branches: branches,
            principalAnglesDeg: encoded.RootElement.GetProperty("principalAnglesDeg").Deserialize<double[]>(),
            revolutions: encoded.RootElement.GetProperty("revolutions").Deserialize<int[]>()));
        Assert.Equal(new[] { -1d, -361d, 0d, 1d, -2d, 0d }, decoded.RootElement.GetProperty("anglesDeg").Deserialize<double[]>());
        Assert.True(decoded.RootElement.GetProperty("flips").GetProperty("flipA1").GetBoolean());
    }

    [Fact]
    public void FanucKnownTurnAxesRestoreSignedHalfTurnBoundaries()
    {
        using var encoded = JsonDocument.Parse(RobotControllerFormats.ConvertRobotControllerConfiguration(
            format: "fanucConfig146", anglesDeg: [-180, 0, 0, 180, 0, -540], branchCode: 0));
        Assert.Equal("N U T, -1, 1, -2", encoded.RootElement.GetProperty("configuration").GetString());
        using var decoded = JsonDocument.Parse(RobotControllerFormats.ConvertRobotControllerConfiguration(
            encoded.RootElement.GetProperty("configuration"),
            principalAnglesDeg: encoded.RootElement.GetProperty("principalAnglesDeg").Deserialize<double[]>()));
        Assert.Equal("fanucConfig146", decoded.RootElement.GetProperty("format").GetString());
        Assert.Equal(new double?[] { -180, null, null, 180, null, -540 },
            decoded.RootElement.GetProperty("anglesDeg").Deserialize<double?[]>());
    }
}
