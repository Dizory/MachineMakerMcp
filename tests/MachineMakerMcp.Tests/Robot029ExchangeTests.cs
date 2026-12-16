using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class Robot029ExchangeTests
{
    [Fact]
    public void HeavyDutyTcpRequiresExplicitChoiceAndUsesAuthoredRotation()
    {
        const string template = "Estun_Robot6AxesHeavyDuty_Template";
        Assert.StartsWith("ROBOT_TCP_MAPPING_CHOICE_REQUIRED", Assert.Throws<McpException>(() =>
            RobotTcpTools.CalculateNativeRobotTcp(default, template, [0, 0, 0], [90, 0, 0], 10)).Message);
        using var result = JsonDocument.Parse(RobotTcpTools.CalculateNativeRobotTcp(default, template,
            [0, 0, 0], [90, 0, 0], 10, rotationTurns: [new(2, 1), new(1, 2), new(3, -3)]));
        Assert.Equal("author", result.RootElement.GetProperty("mappingChoice").GetString());
        var pose = result.RootElement.GetProperty("tcpInToolOwner");
        Assert.Equal(-10, pose[3].GetDouble(), 9);
        Assert.Equal(0, pose[11].GetDouble(), 9);
    }

    [Fact]
    public void ExplicitAxisSpecExchangesValidatedAuthorData()
    {
        foreach (int count in new[] { 4, 5 })
        {
            var input = JsonSerializer.SerializeToElement(new
            {
                name = "Synthetic", @class = $"Robot{count}Axes",
                joints = Enumerable.Range(0, count).Select(i => new
                {
                    axis = new { point = new[] {0, 0, 10 * i}, direction = new[] {0, 1, 0} },
                    min = -90, max = 90
                }),
                flange = new { point = new[] {0, 0, 10 * count} }
            });
            using var first = JsonDocument.Parse(OsdTools.CreateRobotSpec(input, outputFormat: "explicitTree"));
            var spec = first.RootElement.GetProperty("specification");
            using var second = JsonDocument.Parse(OsdTools.CreateRobotSpec(spec, outputFormat: "explicitTree"));
            Assert.True(JsonElement.DeepEquals(first.RootElement.GetProperty("draftArguments"),
                second.RootElement.GetProperty("draftArguments")));
        }
    }

    [Fact]
    public void CalibrationResultRoundTripsMatrixWithZeros()
    {
        double[] matrix = [0, -1, 0, 0, 1, 0, 0, 54, 0, 0, 1, -3, 0, 0, 0, 1];
        using var encoded = JsonDocument.Parse(RobotCalibrationExchange.ConvertResult(matrix: matrix, calibrationType: "FRAME"));
        using var decoded = JsonDocument.Parse(RobotCalibrationExchange.ConvertResult(encoded.RootElement.GetProperty("result")));
        Assert.Equal(matrix, decoded.RootElement.GetProperty("matrix").Deserialize<double[]>());
    }
}
