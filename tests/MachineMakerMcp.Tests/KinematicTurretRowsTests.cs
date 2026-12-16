using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class KinematicTurretRowsTests
{
    [Theory]
    [InlineData("PerRow", 0d)]
    [InlineData("Continuous", 2d)]
    public void AddsTwoRowsWithNativeGeometryAndIndependentToolSelection(string indexing, double secondRowIndex)
    {
        using var source = JsonDocument.Parse("""
            {"name":"Synthetic turret","group":"Turning","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Feed","kind":"linear","parent":"Base","address":"X","direction":[1,0,0],"min":0,"max":100},
              {"id":"Head","kind":"rotary","parent":"Feed","address":"T","direction":[0,0,1],"stations":4,"channel":2}
            ]}
            """);
        using var rows = JsonDocument.Parse("""
            [
              {"count":2,"diameter":40,"overhang":10,"horizontalDelta":5,"evenConnectorsOffset":2,
               "holderClass":"TLatheCutterHolder","toolType":"LatheCutter"},
              {"count":2,"diameter":20,"overhang":-8,"startOffsetAngle":90,"invertOrder":true,
               "holderClass":"TMillToolHolder","toolType":"MillTool",
               "sockets":[{"id":"AxialDrill","number":11,"rotation":[90,0,0]},{"axisValue":1}]}
            ]
            """);
        using var generated = JsonDocument.Parse(OsdTools.GenerateTurretRows(source.RootElement, "Head",
            rows.RootElement, 10, JsonSerializer.SerializeToElement(new { xAxis = "Feed" }), indexing));
        var definition = generated.RootElement.GetProperty("definition");
        var tree = KinematicTree.ForPreview(definition, out var xml);
        var tools = tree.Nodes.Where(node => node.Kind == "tool").ToArray();
        Assert.Equal(new[] { 10, 12, 11, 13 }, tools.Select(node => node.Number));
        Assert.All(tools, node =>
        {
            Assert.Equal(2, node.Channel);
            Assert.Equal("Head", node.Parent);
            Assert.Equal("Head", node.ToolAxis);
            Assert.Equal("Feed", node.FeedAxes["xAxis"]);
        });
        Assert.Equal("LatheCutter", tools[0].ToolType);
        Assert.Equal(22d, tools[1].Origin[0], 8);
        Assert.Equal(-5d, tools[1].Origin[1], 8);
        Assert.Equal(10d, tools[1].Origin[2], 8);
        Assert.Equal("AxialDrill", tools[2].Id);
        Assert.Equal("MillTool", tools[2].ToolType);
        Assert.Equal(-10d, tools[2].Origin[1], 8);
        Assert.Equal(-8d, tools[2].Origin[2], 8);
        Assert.Equal(secondRowIndex, tools[2].ToolAxisValue);
        Assert.Equal(1d, tools[3].ToolAxisValue);
        var orientation = KinematicPoses.Orientation(tools[2]);
        Assert.Equal(1d, orientation[2], 8);
        Assert.Contains(xml.Descendants("SCType"),
            node => (string?)node.Attribute("ID") == "AxialDrill" &&
                    (string?)node.Element("ToolAxisID")?.Attribute("DefaultValue") == "Head");
    }
}
