using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class KinematicSolvePathTests
{
    [Fact]
    public void TracksMovingClosureWithSubstepsAndReportsFirstUnresolvedSample()
    {
        var definition = JsonSerializer.Deserialize<JsonElement>("""
            {"name":"Closure path","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Left","parent":"Base","kind":"linear","address":"X","direction":[1,0,0],"min":0,"max":10},
              {"id":"Right","parent":"Base","kind":"linear","address":"U","direction":[1,0,0],"min":0,"max":20}
            ]}
            """);
        KinematicSolveWaypoint Waypoint(double driver) =>
            new([0, 0, 0], [0, 0, 0], new() { ["U"] = driver });

        var result = JsonSerializer.Deserialize<JsonElement>(OsdTools.SolveKinematicPath(definition,
            "Left", ["X"], [Waypoint(0), Waypoint(8), Waypoint(16)],
            referenceNodeId: "Right", maxLinearStepMm: 2.1, maxSubdivisionDepth: 3));

        Assert.Equal("stopped", result.GetProperty("status").GetString());
        Assert.True(result.GetProperty("sampledOnly").GetBoolean());
        Assert.Equal(2, result.GetProperty("completedWaypoints").GetInt32());
        var samples = result.GetProperty("samples").EnumerateArray().ToArray();
        Assert.Contains(samples, s => s.GetProperty("waypointIndex").GetInt32() == 1 &&
            s.GetProperty("segmentFraction").GetDouble() is > 0 and < 1);
        Assert.All(samples, sample =>
        {
            var pose = sample.GetProperty("pose");
            var commands = pose.GetProperty("positions");
            Assert.InRange(Math.Abs(commands.GetProperty("X").GetDouble() -
                commands.GetProperty("U").GetDouble()), 0, 0.001);
            Assert.InRange(pose.GetProperty("angleErrorDeg").GetDouble(), 0, 0.01);
            Assert.InRange(sample.GetProperty("maxLinearJumpMm").GetDouble(), 0, 2.1);
        });

        Assert.Equal("pose_not_converged", result.GetProperty("failureReason").GetString());
        var failed = result.GetProperty("failedSample");
        Assert.Equal(2, failed.GetProperty("waypointIndex").GetInt32());
        Assert.True(failed.GetProperty("pose").GetProperty("positionErrorMm").GetDouble() > 0.001);
    }
}
