using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class RobotBaseFitAndAutomaticBranchTests
{
    [Fact]
    public void EstimatesUnknownBaseDisplacementAndReportsMeasurementResiduals()
    {
        RobotBaseObservation[] observations =
        [
            new([0, 0, 0], [100, 200, 300]),
            new([10, 0, 0], [100, 210, 300]),
            new([0, 15, 0], [85, 200, 300]),
            new([3, 5, 12], [95, 203, 312]),
            new([0, 0, 0], [100, 200, 300.1])
        ];
        using var fit = JsonDocument.Parse(OsdTools.FitRobotBase(observations));
        var result = fit.RootElement;
        var origin = result.GetProperty("base").GetProperty("origin");
        Assert.Equal(100, origin[0].GetDouble(), 1);
        Assert.Equal(200, origin[1].GetDouble(), 1);
        Assert.Equal(300, origin[2].GetDouble(), 1);
        Assert.InRange(result.GetProperty("base").GetProperty("rotation")[2].GetDouble(), 89.9, 90.1);
        Assert.InRange(result.GetProperty("rmsMm").GetDouble(), 0.02, 0.05);
        Assert.Equal(observations.Length, result.GetProperty("residualsMm").GetArrayLength());
        Assert.Throws<ModelContextProtocol.McpException>(() => OsdTools.FitRobotBase(
            [new([0, 0, 0], [0, 0, 0]), new([1, 0, 0], [1, 0, 0]), new([2, 0, 0], [2, 0, 0])]));
    }

    [Fact]
    public void SamplesAutomaticRotaryStartingPosesAndSelectsANamedAttempt()
    {
        using var setup = JsonDocument.Parse("""
            {"joints":[{"point":[0,0,0],"direction":[0,0,1],"min":-360,"max":360}],
             "flange":{"point":[20,0,0]}}
            """);
        using var layout = JsonDocument.Parse(OsdTools.GenerateRobotLayout("Rotary robot", setup.RootElement));
        var definition = layout.RootElement.GetProperty("draftArguments").GetProperty("definition");
        using var solved = JsonDocument.Parse(OsdTools.SolveRobotLayoutPath(definition,
            [new([0, 20, 0])], automaticBranchCount: 4, branchName: "positive",
            branchNames: ["home", "middle", "negative", "positive"]));
        var result = solved.RootElement;
        Assert.Equal(3, result.GetProperty("selectedBranch").GetInt32());
        var branch = Assert.Single(result.GetProperty("branches").EnumerateArray());
        Assert.Equal("positive", branch.GetProperty("name").GetString());
        Assert.Equal("sampled_within_tolerances", branch.GetProperty("path").GetProperty("status").GetString());
    }
}
