using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class RobotTcpPointFitTests
{
    [Fact]
    public void RecoversTcpFrameFromKnownToolPointsMeasuredAtDifferentFlangePoses()
    {
        double[] pose1 = [1, 0, 0, 100, 0, 1, 0, 200, 0, 0, 1, 300, 0, 0, 0, 1];
        double[] pose2 = [0, -1, 0, 10, 1, 0, 0, 20, 0, 0, 1, 30, 0, 0, 0, 1];
        RobotTcpPointObservation[] observations =
        [
            new(pose1, [0, 0, 0], [101, 202, 303]),
            new(pose2, [10, 0, 0], [-2, 21, 33]),
            new(pose1, [0, 5, 0], [96, 202, 303]),
            new(pose2, [0, 0, 8], [8, 21, 41])
        ];
        using var output = JsonDocument.Parse(OsdTools.FitRobotTcpFromPoints(observations, "TCP"));
        var result = output.RootElement;
        var frame = result.GetProperty("measuredFrame");
        Assert.Equal(1, frame[3].GetDouble(), 9);
        Assert.Equal(2, frame[7].GetDouble(), 9);
        Assert.Equal(3, frame[11].GetDouble(), 9);
        Assert.Equal(-1, frame[1].GetDouble(), 9);
        Assert.Equal(1, frame[4].GetDouble(), 9);
        Assert.Equal(0, result.GetProperty("rmsMm").GetDouble(), 9);
        Assert.True(result.GetProperty("frameEdit").TryGetProperty("id", out var id), output.RootElement.GetRawText());
        Assert.Equal("TCP", id.GetString());
    }
}
