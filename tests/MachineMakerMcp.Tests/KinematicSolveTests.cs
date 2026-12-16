using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicSolveTests
{
    private static readonly JsonElement Definition = JsonSerializer.Deserialize<JsonElement>("""
        {"name":"Fixture", "nodes":[
          {"id":"Base","kind":"base"},
          {"id":"Slide","parent":"Base","kind":"linear","address":"X","direction":[1,0,0],"min":0,"max":10},
          {"id":"Turn","parent":"Slide","kind":"rotary","address":"C","direction":[0,0,1],"min":-180,"max":180},
          {"id":"Probe","parent":"Turn","kind":"fixed","origin":[2,0,0]},
          {"id":"Mirror","parent":"Base","kind":"linear","drive":{"source":"Slide","law":{"type":"polynomial","coefficients":[0,-1,0.01]},"outputAddress":"U"},"direction":[1,0,0],"min":-10,"max":0},
          {"id":"FixtureLift","parent":"Mirror","kind":"linear","address":"Z","direction":[0,0,1],"min":0,"max":10,"home":2},
          {"id":"FixtureFrame","parent":"FixtureLift","kind":"fixed","rotation":[0,0,90]}
        ]}
        """);

    [Fact]
    public void ClosesBetweenMovingBranchesWithFrozenLiftAndDependentSlide()
    {
        var result = Read(OsdTools.SolveKinematicPose(Definition, "Probe", ["x", "C"],
            targetPoint: [3, -5.91, -4], targetRotation: [0, 0, 0], referenceNodeId: "FixtureFrame",
            localPoint: [1, 0, 0], positions: Read("""{"Z":4}""")));

        Assert.Equal("converged", result.GetProperty("status").GetString());
        var commands = result.GetProperty("positions");
        Assert.Equal(3, commands.GetProperty("X").GetDouble(), 3);
        Assert.Equal(90, commands.GetProperty("C").GetDouble(), 2);
        Assert.Equal(4, commands.GetProperty("Z").GetDouble());
        Assert.Equal(-2.91, result.GetProperty("axisPositions").GetProperty("U").GetDouble(), 3);
        var preview = Read(OsdTools.PreviewMachineKinematics(Definition, commands));
        Assert.Equal(-2.91, preview.GetProperty("axisPositions").GetProperty("U").GetDouble(), 3);
    }

    [Fact]
    public void ReturnsBoundedCandidateForTargetBeyondTravel()
    {
        var result = Read(OsdTools.SolveKinematicPose(Definition, "Probe", ["X"], targetPoint: [20, 0, 0]));
        Assert.Equal("not_converged", result.GetProperty("status").GetString());
        Assert.Equal(10, result.GetProperty("positions").GetProperty("X").GetDouble());
        Assert.Equal(8, result.GetProperty("positionErrorMm").GetDouble());
    }

    [Fact]
    public void SolvesOrientationOnlyFromHalfTurn()
    {
        var result = Read(OsdTools.SolveKinematicPose(Definition, "Probe", ["C"], targetRotation: [0, 0, 180]));
        Assert.Equal("converged", result.GetProperty("status").GetString());
        Assert.InRange(result.GetProperty("angleErrorDeg").GetDouble(), 0, 0.01);
    }

    [Fact]
    public void VerifiesFixedPoseAndRejectsDependentCommand()
    {
        var result = Read(OsdTools.SolveKinematicPose(Definition, "Probe", [], targetPoint: [2, 0, 0]));
        Assert.Equal("converged", result.GetProperty("status").GetString());
        Assert.Throws<McpException>(() => OsdTools.SolveKinematicPose(Definition, "Probe", ["U"],
            targetPoint: [2, 0, 0]));
    }

    private static JsonElement Read(string json) => JsonSerializer.Deserialize<JsonElement>(json);
}
