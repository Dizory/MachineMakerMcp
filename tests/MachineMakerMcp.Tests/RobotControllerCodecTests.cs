using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class RobotControllerCodecTests
{
    [Fact]
    public void TurnsAreSignedAndCouplingsConsumeUnwrappedValues()
    {
        var definition = RobotConfigurationTests.MakeRobot("RRPR");
        RobotControllerTools.AxisMapping[] mapping =
        [
            new("A2", "J2", -0.5, 0, Period: 720, PrincipalMin: -360),
            new("A3", "Z", 1, 0, new() { ["J2"] = 0.1 })
        ];
        using var forward = JsonDocument.Parse(RobotControllerTools.MapRobotControllerCoordinates(
            definition, "Synthetic", mapping, JsonSerializer.SerializeToElement(new { j2 = -360, z = 60 }),
            turns: new() { ["J2"] = 1 }));
        var internalPositions = forward.RootElement.GetProperty("positions");
        Assert.Equal(-180, internalPositions.GetProperty("A2").GetDouble());
        Assert.Equal(96, internalPositions.GetProperty("A3").GetDouble());
        using var reverse = JsonDocument.Parse(RobotControllerTools.MapRobotControllerCoordinates(
            definition, "Synthetic", mapping, internalPositions, "internalToController"));
        Assert.Equal(-360, reverse.RootElement.GetProperty("positions").GetProperty("J2").GetDouble());
        Assert.Equal(1, reverse.RootElement.GetProperty("turns").GetProperty("J2").GetInt32());
        using var negative = JsonDocument.Parse(RobotControllerTools.MapRobotControllerCoordinates(
            definition, "Synthetic", mapping, JsonSerializer.SerializeToElement(new { A2 = 180, A3 = 24 }),
            "internalToController"));
        // The lower endpoint belongs to turn zero under the declared convention.
        Assert.Equal(0, negative.RootElement.GetProperty("turns").GetProperty("J2").GetInt32());

        RobotControllerTools.AxisMapping[] positiveInterval = [new("A2", "J2", 1, Period: 360, PrincipalMin: 0)];
        using var negativeTurn = JsonDocument.Parse(RobotControllerTools.MapRobotControllerCoordinates(
            definition, "Synthetic", positiveInterval, JsonSerializer.SerializeToElement(new { A2 = -1 }),
            "internalToController"));
        Assert.Equal(359, negativeTurn.RootElement.GetProperty("positions").GetProperty("J2").GetDouble());
        Assert.Equal(-1, negativeTurn.RootElement.GetProperty("turns").GetProperty("J2").GetInt32());
    }

    [Fact]
    public void ExplicitConfigurationTableRoundTripsAndRejectsDuplicateTuples()
    {
        using var table = JsonDocument.Parse("""{"012":{"flipA1":true,"flipA3":false,"flipA5":true}}""");
        using var decoded = JsonDocument.Parse(RobotControllerConfigurationCodec.MapRobotControllerConfiguration(
            "Synthetic", table.RootElement, code: "012"));
        var flags = decoded.RootElement.GetProperty("flips").Deserialize<RobotControllerConfigurationCodec.Flips>(JsonSerializerOptions.Web);
        using var encoded = JsonDocument.Parse(RobotControllerConfigurationCodec.MapRobotControllerConfiguration(
            "Synthetic", table.RootElement, flips: flags));
        Assert.Equal("012", encoded.RootElement.GetProperty("code").GetString());

        using var invalid = JsonDocument.Parse("""
            {"a":{"flipA1":true,"flipA3":false,"flipA5":true},"b":{"flipA1":true,"flipA3":false,"flipA5":true}}
            """);
        Assert.Throws<ModelContextProtocol.McpException>(() =>
            RobotControllerConfigurationCodec.MapRobotControllerConfiguration("Synthetic", invalid.RootElement, code: "a"));
    }
}
