using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class PalletizingWristPositionTests
{
    [Fact]
    public void EnumeratesVerifiedBranchesForPlanarArmAndSelectsFlags()
    {
        using var setup = JsonDocument.Parse("""
            {
              "base":{"origin":[10,20,30],"rotation":[0,0,90]},
              "joints":[
                {"point":[0,0,0],"direction":[0,0,1],"min":-360,"max":360},
                {"point":[0,0,15],"direction":[0,-1,0],"scale":-2,"design":15,"home":15,"min":-360,"max":360},
                {"point":[100,0,15],"direction":[0,1,0],"min":-360,"max":360},
                {"point":[180,0,15],"direction":[0,0,1],"min":-360,"max":360}
              ],
              "flange":{"point":[180,0,15]}
            }
            """);
        using var layout = JsonDocument.Parse(OsdTools.GenerateRobotLayout("Planar", setup.RootElement, "Palletizing"));
        using var all = JsonDocument.Parse(OsdTools.SolvePalletizingWristPosition(layout.RootElement, [-10, 115, 60]));
        Assert.Equal("verified", all.RootElement.GetProperty("status").GetString());
        var branches = all.RootElement.GetProperty("branches").EnumerateArray().ToArray();
        Assert.Equal(4, branches.Length);
        Assert.All(branches, branch => Assert.InRange(branch.GetProperty("positionErrorMm").GetDouble(), 0, 1e-8));
        using var selected = JsonDocument.Parse(OsdTools.SolvePalletizingWristPosition(layout.RootElement,
            [-10, 115, 60], baseFlip: true, elbowUp: false));
        var branch = Assert.Single(selected.RootElement.GetProperty("branches").EnumerateArray());
        Assert.True(branch.GetProperty("baseFlip").GetBoolean());
        Assert.False(branch.GetProperty("elbowUp").GetBoolean());

        using var singular = JsonDocument.Parse(OsdTools.SolvePalletizingWristPosition(layout.RootElement, [10, 20, 60]));
        Assert.Equal("base_singularity", singular.RootElement.GetProperty("status").GetString());
    }
}
