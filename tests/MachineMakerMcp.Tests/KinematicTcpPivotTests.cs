using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicTcpPivotTests
{
    [Fact]
    public void RecoversTheOffsetAndFixedPointAndRejectsSingleAxisPoses()
    {
        double[] identity = [1, 0, 0, 90, 0, 1, 0, 180, 0, 0, 1, 270, 0, 0, 0, 1];
        double[] aroundX = [1, 0, 0, 90, 0, 0, -1, 230, 0, 1, 0, 280, 0, 0, 0, 1];
        double[] aroundY = [0, 0, 1, 70, 0, 1, 0, 180, -1, 0, 0, 310, 0, 0, 0, 1];
        var rotations = JsonSerializer.SerializeToElement(new[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 });
        var poses = JsonSerializer.SerializeToElement(new[] { identity, aroundX, aroundY });
        using var result = JsonDocument.Parse(OsdTools.CalibrateRobotTcp(poses, "KukaRobotTemplate", rotations));
        var fit = result.RootElement;
        var offset = fit.GetProperty("tcpInFlangeMm");
        var point = fit.GetProperty("fixedPointInBaseMm");
        Assert.False(fit.GetProperty("orientationDetermined").GetBoolean());
        Assert.Equal(0, fit.GetProperty("quality").GetProperty("rmsMm").GetDouble(), 10);
        using var imported = JsonDocument.Parse(OsdTools.CalculateRobotTcp("KukaRobotTemplate", fit.GetProperty("tcp")));
        var matrix = imported.RootElement.GetProperty("tcpInOwner");
        for (int axis = 0; axis < 3; axis++)
        {
            double expectedOffset = 10 * (axis + 1);
            Assert.Equal(expectedOffset, offset[axis].GetDouble(), 10);
            Assert.Equal(100 * (axis + 1), point[axis].GetDouble(), 10);
            Assert.Equal(expectedOffset, matrix[4 * axis + 3].GetDouble(), 10);
        }

        var singleAxis = JsonSerializer.SerializeToElement(new[] { identity, aroundX, aroundX });
        var error = Assert.Throws<McpException>(() => OsdTools.CalibrateRobotTcp(singleAxis));
        Assert.Contains("do not determine the TCP position", error.Message);
    }
}
