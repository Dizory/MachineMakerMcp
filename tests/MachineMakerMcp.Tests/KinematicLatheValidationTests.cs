using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class KinematicLatheValidationTests
{
    [Fact]
    public void IndexesInvertedTurretAndReportsOffPlaneTcpInChuckFrame()
    {
        var settings = JsonSerializer.Deserialize<JsonElement>("""
            {"axes":{"T":{"scale":-1}},"turrets":{"T":{"stations":4,"radius":60}}}
            """);
        var layout = OsdTools.GenerateLatheLayout("LatheMillingMachine_ZX_Turret_B_Tailstock", settings);
        var definition = JsonSerializer.Deserialize<JsonElement>(layout).GetProperty("definition");
        var result = JsonSerializer.Deserialize<JsonElement>(OsdTools.ValidateLatheKinematics(definition, "MainSpindle",
            toolPoints: new() { ["Tool2"] = [5,0,0], ["Tool3"] = [0,0.2,0] }));
        var tools = result.GetProperty("tools");
        Assert.Equal(2,tools.GetArrayLength());
        Assert.Equal(1,tools[0].GetProperty("atStation").GetProperty("T").GetInt32());
        Assert.True(tools[0].GetProperty("withinTolerance").GetBoolean());
        Assert.Equal(0.2,tools[1].GetProperty("signedOffsetMm").GetDouble(), 9);
        var issue = Assert.Single(result.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("LATHE_TCP_OUT_OF_PLANE",issue.GetProperty("code").GetString());
        Assert.Equal("Tool3",issue.GetProperty("toolId").GetString());
    }
}
