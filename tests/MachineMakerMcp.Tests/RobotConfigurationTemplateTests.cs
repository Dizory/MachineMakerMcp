using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class RobotConfigurationTemplateTests
{
    [Fact]
    public void UnknownPayloadRoundTripsAndAmbiguousPayloadFailsInBothDirections()
    {
        using var branches = JsonDocument.Parse("""
            [
              {"flips":{"flipA1":true,"flipA3":false,"flipA5":false},
               "template":{"state":[8,{"$field":"Turn"}],"echo":{"$field":"Turn"}}},
              {"flips":{"flipA1":false,"flipA3":false,"flipA5":false},
               "template":{"state":[8,0],"echo":0}}
            ]
            """);
        using var flips = JsonDocument.Parse("""{"flipA1":true,"flipA3":false,"flipA5":false}""");
        using var turns = JsonDocument.Parse("""{"Turn":-2}""");
        using var encoded = JsonDocument.Parse(RobotConfigurationTemplates.MapRobotControllerConfigurationTemplate(
            "Synthetic", branches.RootElement, flips: flips.RootElement, fields: turns.RootElement));
        var payload = encoded.RootElement.GetProperty("configuration");
        Assert.Equal(-2, payload.GetProperty("state")[1].GetInt32());
        using var decoded = JsonDocument.Parse(RobotConfigurationTemplates.MapRobotControllerConfigurationTemplate(
            "Synthetic", branches.RootElement, configuration: payload));
        Assert.True(decoded.RootElement.GetProperty("flips").GetProperty("flipA1").GetBoolean());
        Assert.Equal(-2, decoded.RootElement.GetProperty("fields").GetProperty("Turn").GetInt32());

        using var zero = JsonDocument.Parse("""{"Turn":0}""");
        using var ambiguous = JsonDocument.Parse("""{"echo":0,"state":[8,0]}""");
        using var conflicting = JsonDocument.Parse("""{"echo":1,"state":[8,-2]}""");
        Assert.Throws<McpException>(() => RobotConfigurationTemplates.MapRobotControllerConfigurationTemplate(
            "Synthetic", branches.RootElement, flips: flips.RootElement, fields: zero.RootElement));
        Assert.Throws<McpException>(() => RobotConfigurationTemplates.MapRobotControllerConfigurationTemplate(
            "Synthetic", branches.RootElement, configuration: ambiguous.RootElement));
        Assert.Throws<McpException>(() => RobotConfigurationTemplates.MapRobotControllerConfigurationTemplate(
            "Synthetic", branches.RootElement, configuration: conflicting.RootElement));
    }
}
