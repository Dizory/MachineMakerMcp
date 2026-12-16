using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class KinematicMillingValidationTests
{
    [Fact]
    public void ChecksRelativeSignsAndSeparatesMissingAxesFromMismatches()
    {
        using var machine = JsonDocument.Parse("""
            {"name":"Split XYZ","nodes":[
                {"id":"Base","kind":"base"},
                {"id":"SlideX","kind":"linear","parent":"Base","address":"X1","direction":[1,0,0],"min":-100,"max":100},
                {"id":"SlideZ","kind":"linear","parent":"SlideX","address":"Z1","direction":[0,0,1],"scale":-1,"min":-100,"max":100},
                {"id":"SpindleTool","kind":"tool","parent":"SlideZ","number":1},
                {"id":"TableY","kind":"linear","parent":"Base","address":"Y1","direction":[0,1,0],"scale":-1,"min":-100,"max":100},
                {"id":"Stock","kind":"workpiece","parent":"TableY","number":1}
            ]}
            """);
        using var result = JsonDocument.Parse(OsdTools.ValidateMillingKinematics(machine.RootElement,
            "SpindleTool", "Stock", ["X1", "Y1", "Z1"]));
        Assert.Equal("mismatch", result.RootElement.GetProperty("status").GetString());
        var issues = result.RootElement.GetProperty("issues").EnumerateArray().ToArray();
        var direction = Assert.Single(issues, item => item.GetProperty("code").GetString() == "AXIS_RELATIVE_DIRECTION");
        Assert.Equal("Z1", direction.GetProperty("subject").GetString());
        Assert.Equal(-1, direction.GetProperty("facts").GetProperty("actual")[2].GetDouble());
        var basis = Assert.Single(issues, item => item.GetProperty("code").GetString() == "AXIS_BASIS");
        Assert.Equal(-1, basis.GetProperty("facts").GetProperty("determinant").GetDouble());

        using var missing = JsonDocument.Parse(OsdTools.ValidateMillingKinematics(machine.RootElement,
            "SpindleTool", "Stock", ["X1", "Y1", "UNKNOWN"]));
        Assert.Equal("uncheckable", missing.RootElement.GetProperty("status").GetString());
        Assert.All(missing.RootElement.GetProperty("issues").EnumerateArray(),
            item => Assert.Equal("uncheckable", item.GetProperty("status").GetString()));
    }
}
