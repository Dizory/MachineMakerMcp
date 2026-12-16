using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class RobotMeasuredFrameAndDriveTests
{
    [Fact]
    public void ReconstructsFrameAndResolvesUserDrive()
    {
        double[][] poses =
        [
            [1,0,0,-1, 0,1,0,-2, 0,0,1,-3, 0,0,0,1],
            [0,-1,0,2, 1,0,0,-1, 0,0,1,-3, 0,0,0,1],
            [1,0,0,-1, 0,0,-1,3, 0,1,0,-2, 0,0,0,1]
        ];
        var directions = JsonSerializer.SerializeToElement(new[]
        {
            new { flangePose = poses[0], xDirection = new[] { 0, 1, 0 }, yDirection = new[] { 0, 0, 1 } },
            new { flangePose = poses[2], xDirection = new[] { 0, 0, 1 }, yDirection = new[] { 0, -1, 0 } }
        });
        using var fit = JsonDocument.Parse(RobotTcpFrameCalibrationTools.CalibrateRobotTcpFrame(
            JsonSerializer.SerializeToElement(poses), directions));
        var measured = fit.RootElement.GetProperty("measuredFrame");
        double[] expected = [0,0,1,1, 1,0,0,2, 0,1,0,3, 0,0,0,1];
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], measured[i].GetDouble(), 9);

        using var profile = JsonDocument.Parse(RobotTcpTools.CalculateNativeRobotTcp(default, "AbbRobotTemplate",
            nodeId: "TCP", measuredFrame: measured));
        Assert.Equal(expected[2], profile.RootElement.GetProperty("tcpInToolOwner")[2].GetDouble(), 9);
        Assert.NotEqual(measured.GetRawText(), profile.RootElement.GetProperty("tcpVisualWithOwnerAtConnector").GetRawText());

        using var setup = JsonDocument.Parse("""
            {"joints":[
              {"point":[0,0,0],"direction":[0,0,1],"min":-45,"max":45},
              {"point":[0,0,0],"direction":[0,0,1],"min":-90,"max":90,"drive":{"source":"Joint1","ratio":2}}
             ],"flange":{"point":[0,0,0]}}
            """);
        using var layout = JsonDocument.Parse(OsdTools.GenerateRobotLayout("Coupled calibration", setup.RootElement));
        var result = layout.RootElement;
        var definition = result.GetProperty("draftArguments").GetProperty("definition");
        using var preview = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(definition,
            JsonSerializer.SerializeToElement(new { A1 = 30 }), result.GetProperty("robotInput")));
        var tcp = preview.RootElement.GetProperty("nodes").EnumerateArray()
            .Single(node => node.GetProperty("id").GetString() == "TCP").GetProperty("worldMatrix");
        Assert.Equal(-1, tcp[1].GetDouble(), 9);
        Assert.Equal(1, tcp[4].GetDouble(), 9);
    }
}
