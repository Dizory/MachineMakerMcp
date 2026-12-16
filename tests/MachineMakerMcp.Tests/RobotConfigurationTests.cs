using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class RobotConfigurationTests
{
    [Theory]
    [InlineData("Scara4Axes", "RRPR")]
    [InlineData("ScaraColumn4Axes", "PRRR")]
    [InlineData("Robot4Axes", "RRRR")]
    [InlineData("Palletizing", "RRRR")]
    [InlineData("Robot5Axes", "RRRRR")]
    [InlineData("Robot6Axes", "RRRRRR")]
    [InlineData("Robot6AxesHeavyDuty", "RRRRRR")]
    [InlineData("Robot6AxesFlexibleHeavyDuty", "RRRRRR")]
    [InlineData("OffsetWrist6Axes", "RRRRRR")]
    [InlineData("NearSphericalWrist6Axes", "RRRRRR")]
    [InlineData("Cobot6Axes", "RRRRRR")]
    [InlineData("Cobot7Axes", "RRRRRRR")]
    public void SyntheticConfigurationIsVerifiedAndWindowFiltersCandidates(string mechanism, string joints)
    {
        var definition = MakeRobot(joints);
        var axes = Enumerable.Range(1, joints.Length).Select(i => "A" + i).ToArray();
        var target = KinematicPoses.Solve(KinematicTree.ForPreview(definition),
            JsonSerializer.SerializeToElement(new Dictionary<string, double> { [axes[^1]] = 10 }))
            .Single(p => p.Node.Id == "TCP").World;
        var seeds = new Dictionary<string, Dictionary<string, double>>
        {
            ["accepted"] = new() { [axes[^1]] = 10 },
            ["other"] = new() { [axes[^1]] = 8 }
        };
        var windows = new Dictionary<string, Dictionary<string, RobotConfigurationTools.JointWindow>>
        {
            ["other"] = new() { [axes[^1]] = new(-90, -80) }
        };
        using var solution = JsonDocument.Parse(RobotConfigurationTools.SolveRobotConfiguration(
            definition, mechanism, "TCP", axes, target, seeds, "geometricHint", "other",
            configurationWindows: windows));
        Assert.Equal("accepted", solution.RootElement.GetProperty("selected").GetProperty("configuration").GetString());
        var other = solution.RootElement.GetProperty("candidates")[1];
        Assert.False(other.GetProperty("withinConfiguration").GetBoolean());
    }

    [Fact]
    public void ControllerProfileRoundTripsSignedScaledAndCoupledCommands()
    {
        var definition = MakeRobot("RRPR");
        RobotControllerTools.AxisMapping[] mapping =
        [
            new("A2", "J1", -2, 5),
            new("A3", "Z", 0.1, 0, new() { ["J1"] = 0.5 })
        ];
        using var converted = JsonDocument.Parse(RobotControllerTools.MapRobotControllerCoordinates(
            definition, "Synthetic", mapping, JsonSerializer.SerializeToElement(new { j1 = 2, z = 10 })));
        var positions = converted.RootElement.GetProperty("positions");
        Assert.Equal(1, positions.GetProperty("A2").GetDouble());
        Assert.Equal(2, positions.GetProperty("A3").GetDouble());
        using var reverse = JsonDocument.Parse(RobotControllerTools.MapRobotControllerCoordinates(
            definition, "Synthetic", mapping, positions, "internalToController"));
        Assert.Equal(2, reverse.RootElement.GetProperty("positions").GetProperty("J1").GetDouble());
        Assert.Equal(10, reverse.RootElement.GetProperty("positions").GetProperty("Z").GetDouble());
    }

    internal static JsonElement MakeRobot(string kinds)
    {
        var setup = JsonSerializer.SerializeToElement(new
        {
            joints = kinds.Select((kind, i) => new
            {
                kind = kind == 'P' ? "linear" : "rotary",
                point = new[] { 30 * i, 0, i % 2 == 0 ? 0 : 10 },
                direction = kind == 'P' || i % 2 == 0 ? new[] { 0, 0, 1 } : new[] { 0, 1, 0 },
                min = -180, max = 180
            }),
            flange = new { point = new[] { 30 * kinds.Length, 0, 10 } }
        });
        using var layout = JsonDocument.Parse(OsdTools.GenerateRobotLayout("Synthetic", setup));
        return layout.RootElement.GetProperty("draftArguments").GetProperty("definition").Clone();
    }
}
