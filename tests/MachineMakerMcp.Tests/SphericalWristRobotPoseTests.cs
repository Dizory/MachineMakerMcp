using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SphericalWristRobotPoseTests
{
    [Fact]
    public void RecoversEightBranchesAndVerifiesFullTcpWithAnOffsetAndRotatedBase()
    {
        using var layout = Layout();
        var target = Target(layout, new { A1 = 30, A2 = 20, A3 = 40, A4 = 10, A5 = 50, A6 = -32 });
        using var solved = JsonDocument.Parse(OsdTools.SolveSphericalWristRobotPose(layout.RootElement, target));
        Assert.Equal("verified", solved.RootElement.GetProperty("status").GetString());
        var branches = solved.RootElement.GetProperty("branches").EnumerateArray().ToArray();
        Assert.Equal(8, branches.Length);
        Assert.All(branches, branch =>
        {
            Assert.InRange(branch.GetProperty("positionErrorMm").GetDouble(), 0, 1e-8);
            Assert.InRange(branch.GetProperty("angleErrorDeg").GetDouble(), 0, 1e-8);
        });
        using var selected = JsonDocument.Parse(OsdTools.SolveSphericalWristRobotPose(layout.RootElement, target,
            baseFlip: true, elbowUp: true, wristFlip: true));
        var branch = Assert.Single(selected.RootElement.GetProperty("branches").EnumerateArray());
        Assert.True(branch.GetProperty("baseFlip").GetBoolean());
        Assert.True(branch.GetProperty("elbowUp").GetBoolean());
        Assert.True(branch.GetProperty("wristFlip").GetBoolean());
    }

    [Fact]
    public void DiagnosesSingularWristAndRejectsAnOffsetWrist()
    {
        using var layout = Layout();
        var target = Target(layout, new { A1 = 0, A2 = 0, A3 = 40, A4 = 0, A5 = 0, A6 = 0 });
        using var solved = JsonDocument.Parse(OsdTools.SolveSphericalWristRobotPose(layout.RootElement,
            target, baseFlip: false, elbowUp: true));
        Assert.Equal("singular", solved.RootElement.GetProperty("status").GetString());
        Assert.Contains("wrist", solved.RootElement.GetProperty("singularities").EnumerateArray().Select(e => e.GetString()));

        using var offset = Layout(offset: 5);
        var exception = Assert.Throws<McpException>(() => OsdTools.SolveSphericalWristRobotPose(offset.RootElement, target));
        Assert.Contains("outside_profile", exception.Message);
    }

    private static double[] Target(JsonDocument layout, object positions)
    {
        var definition = layout.RootElement.GetProperty("draftArguments").GetProperty("definition");
        var tree = KinematicTree.ForPreview(definition);
        return KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(positions)).Single(pose => pose.Node.Id == "TCP").World;
    }

    private static JsonDocument Layout(int offset = 0)
    {
        object Joint(int[] point, int[] direction, int scale = 1) => new { point, direction, min = -360, max = 360, scale };
        var setup = JsonSerializer.SerializeToElement(new
        {
            @base = new { origin = new[] { 10, 20, 30 }, rotation = new[] { 15, 20, 30 } },
            joints = new[]
            {
                Joint([0, 0, 0], [0, 0, 1]), Joint([0, 0, 15], [0, -1, 0]),
                Joint([100, 0, 15], [0, -1, 0]), Joint([180, 0, 15], [1, 0, 0]),
                Joint([180, offset, 15], [0, 1, 0], scale: -1), Joint([180, 0, 15], [-1, 0, 0])
            },
            flange = new { point = new[] { 190, 0, 15 }, rotation = new[] { 5, 15, 25 } },
            tcp = new { origin = new[] { 3, 5, 7 }, rotation = new[] { 20, 15, 10 } }
        });
        return JsonDocument.Parse(OsdTools.GenerateRobotLayout("Spherical wrist", setup, "Robot6Axes"));
    }
}
