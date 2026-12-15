using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicTcpTests
{
    [Theory]
    [InlineData("KukaRobotTemplate", -20, 2.5, -30, "A")]
    [InlineData("FanucRobotTemplate", 20, -2.5, -30, "W")]
    [InlineData("AbbRobotTemplate", 10, 32.5, 30, "q1")]
    [InlineData("UniversalRobotTemplate", -2.5, 20, 30, "RX")]
    public void ComposesTypedTcpAndReturnsTemplateValues(string template, double x, double y, double z, string field)
    {
        double half = Math.Sqrt(0.5);
        double[] input = template switch
        {
            "KukaRobotTemplate" or "FanucRobotTemplate" => [90, 0, 90],
            "AbbRobotTemplate" => [half, 0, 0, half],
            _ => [0, Math.PI / 2, 0]
        };
        var tcp = JsonSerializer.SerializeToElement(new { position = new[] { 10, 20, 30 }, rotation = input, toolLength = 12.5 });
        using var calculated = JsonDocument.Parse(OsdTools.CalculateRobotTcp(template, tcp, "Schema/Flange/Tcp"));
        var result = calculated.RootElement;
        var matrix = Values(result.GetProperty("tcpInOwner"));
        Assert.Equal(x, matrix[3], 8);
        Assert.Equal(y, matrix[7], 8);
        Assert.Equal(z, matrix[11], 8);
        Assert.True(AssemblyTools.IsRigid(matrix));
        var visual = Values(result.GetProperty("tcpVisualInConnector"));
        if (template is "AbbRobotTemplate" or "UniversalRobotTemplate")
        {
            Assert.Equal(-y, visual[3], 8);
            Assert.Equal(-x, visual[7], 8);
            Assert.Equal(-z, visual[11], 8);
        }
        else
        {
            Assert.Equal(x, visual[3], 8);
            Assert.Equal(y, visual[7], 8);
            Assert.Equal(z, visual[11], 8);
        }

        var edits = result.GetProperty("templateEdits").EnumerateArray().ToDictionary(
            item => item.GetProperty("path").GetString()!, item => item.GetProperty("value").GetDouble());
        Assert.Equal(12.5, edits["MachineDimensions/ToolData/ToolLength"]);
        Assert.Equal(10, edits["MachineDimensions/ToolData/X"]);
        Assert.Equal(field == "q1" ? half : input[0], edits["MachineDimensions/ToolData/" + field], 12);

        var edit = result.GetProperty("frameEdit");
        Assert.Equal("Schema/Flange/Tcp", edit.GetProperty("id").GetString());
        var definition = JsonSerializer.SerializeToElement(new
        {
            name = "Synthetic TCP",
            nodes = new object[]
            {
                new { id = "Base", kind = "base" },
                new { id = "Tcp", kind = "fixed", parent = "Base",
                    origin = edit.GetProperty("origin"), rotation = edit.GetProperty("rotation") }
            }
        });
        var frame = KinematicPoses.Solve(KinematicTree.ForPreview(definition), null).Last().World;
        foreach (var (expected, actual) in matrix.Zip(frame)) Assert.Equal(expected, actual, 8);
    }

    [Fact]
    public void UsesTurnedToolLengthAndDoesNotProduceDefaultOrientationTemplateEdits()
    {
        using var tcp = JsonDocument.Parse("""
            {"position":[10,20,30],"rotation":[0,0,0],"toolLength":12.5,"toolOrientation":"XPositive"}
            """);
        using var result = JsonDocument.Parse(OsdTools.CalculateRobotTcp("KukaRobotTemplate", tcp.RootElement));
        var pose = Values(result.RootElement.GetProperty("tcpInOwner"));
        Assert.Equal(-20, pose[3], 8);
        Assert.Equal(2.5, pose[7], 8);
        Assert.Equal(-30, pose[11], 8);
        Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("templateEdits").ValueKind);
        Assert.Throws<McpException>(() => OsdTools.CalculateRobotTcp("Kuka_Delta_Template", tcp.RootElement));
    }

    private static double[] Values(JsonElement array) => array.EnumerateArray().Select(value => value.GetDouble()).ToArray();
}
