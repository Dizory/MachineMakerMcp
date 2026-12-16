using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class KinematicDeltaTests
{
    [Fact]
    public void RoundTripsBothAssembliesAndChecksReachAndLimitsInRotatedBase()
    {
        var geometry = new KinematicDeltaGeometry(100, 50, 60, 200,
            [-80, -80, -80], [80, 80, 80], [10, 20, 30], [90, 0, 0]);
        double[] joints = [12, -9, 20];
        var lower = Read(OsdTools.SolveDeltaKinematics(geometry, joints, platformBranch: "negative"));
        var upper = Read(OsdTools.SolveDeltaKinematics(geometry, joints, platformBranch: "positive"));

        foreach (var (forward, branch, root) in new[] { (lower, "negative", "minus"), (upper, "positive", "plus") })
        {
            Assert.Equal("closed", forward.GetProperty("status").GetString());
            var target = forward.GetProperty("centerMm").Deserialize<double[]>()!;
            var inverse = Read(OsdTools.SolveDeltaKinematics(geometry, centerMm: target, armBranches: [root, root, root]));
            Assert.Equal("closed", inverse.GetProperty("status").GetString());
            Assert.Equal(branch, inverse.GetProperty("platformBranch").GetString());
            Assert.Equal(joints, inverse.GetProperty("anglesDeg").Deserialize<double[]>()!
                .Select(value => Math.Round(value, 8)));
            foreach (var leg in inverse.GetProperty("legs").EnumerateArray())
                Assert.InRange(Math.Abs(leg.GetProperty("rodErrorMm").GetDouble()), 0, 1e-6);
            var preview = Read(OsdTools.PreviewMachineKinematics(forward.GetProperty("definition")));
            var platform = preview.GetProperty("nodes").EnumerateArray()
                .Single(node => node.GetProperty("id").GetString() == "Platform");
            Assert.Equal(target.Select(value => Math.Round(value, 8)),
                platform.GetProperty("coordinatesMm").Deserialize<double[]>()!.Select(value => Math.Round(value, 8)));
        }

        Assert.Equal("unreachable", Read(OsdTools.SolveDeltaKinematics(geometry, centerMm: [500, 20, 30],
            armBranches: ["minus", "minus", "minus"])).GetProperty("status").GetString());
        Assert.Equal("axis_limit", Read(OsdTools.SolveDeltaKinematics(geometry, [81, 0, 0],
            platformBranch: "negative")).GetProperty("status").GetString());
        var stretched = geometry with { RodMm = 110 };
        var tangent = Read(OsdTools.SolveDeltaKinematics(stretched, [0, 0, 0], platformBranch: "negative"));
        Assert.Equal("closed", tangent.GetProperty("status").GetString());
        Assert.Equal("tangent", tangent.GetProperty("platformBranch").GetString());
    }

    private static JsonElement Read(string json) => JsonSerializer.Deserialize<JsonElement>(json);
}
