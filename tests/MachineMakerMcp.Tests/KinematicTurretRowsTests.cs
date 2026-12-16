using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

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

    [Fact]
    public void ReplacesOneLatheLayoutTurretWhilePreservingItsSubmachineAndIsolatingOtherBranches()
    {
        using var settings = JsonDocument.Parse("""
            {"turrets":{"T1":{"stations":4},"T2":{"stations":3}}}
            """);
        using var layout = JsonDocument.Parse(OsdTools.GenerateLatheLayout(
            "LatheMillingMachine_Dual_ZX_Turret_B_Sub_Spindle", settings.RootElement));
        var source = JsonNode.Parse(layout.RootElement.GetProperty("definition").GetRawText())!.AsObject();
        var nodes = source["nodes"]!.AsArray();
        var image = JsonSerializer.SerializeToNode(new { path = "synthetic.osd", sha256 = new string('a', 64) })!;
        nodes.Single(node => node!["id"]!.GetValue<string>() == "AxisT1")!["image"] = image.DeepClone();
        var firstSocket = nodes.Single(node => node!["id"]!.GetValue<string>() == "Turret1Tool1")!;
        firstSocket["holderClass"] = "TLatheCutterHolder";
        firstSocket["toolType"] = "LatheCutter";
        firstSocket["defaultClampId"] = 2;
        nodes.Add(JsonNode.Parse("""
            {"id":"TurretAttachment","parent":"AxisT1","kind":"fixed","visibleWithTool":"Turret1Tool1"}
            """));
        nodes.Add(JsonNode.Parse("""
            {"id":"AttachmentTool","parent":"TurretAttachment","kind":"tool","number":5,
             "toolAxis":"AxisT1","toolAxisValue":1}
            """));
        using var rows = JsonDocument.Parse("""
            [{"count":1,"diameter":40,"sockets":[{"axisValue":0}]},
             {"count":1,"diameter":20,"firstAxisValue":1,"sockets":[{"number":6}]}]
            """);

        using var output = JsonDocument.Parse(OsdTools.GenerateTurretRows(JsonSerializer.SerializeToElement(source),
            "AxisT1", rows.RootElement, replaceExisting: true));
        var definition = output.RootElement.GetProperty("definition");
        var tree = KinematicTree.ForPreview(definition);
        var tools = tree.Nodes.Where(node => node.Parent == "AxisT1" && node.Kind == "tool").ToArray();
        Assert.Equal(new[] { "Turret1Tool1", "AxisT1Socket6" }, tools.Select(tool => tool.Id));
        Assert.Equal(new[] { 1, 6 }, tools.Select(tool => tool.Number));
        Assert.Equal(new double[] { -20, 0, 0 }, tools[0].Origin);
        Assert.Equal(1d, tools[1].ToolAxisValue);
        Assert.Equal(0d, tools[1].Origin[0], 8);
        Assert.Equal(10d, tools[1].Origin[1], 8);
        Assert.Equal("TLatheCutterHolder", tools[0].HolderClass);
        Assert.Equal("LatheCutter", tools[0].ToolType);
        Assert.Equal(2, tools[0].DefaultClampId);
        Assert.All(tools, tool =>
        {
            Assert.Equal("AxisX1", tool.FeedAxes["xAxis"]);
            Assert.Equal("AxisZ1", tool.FeedAxes["zAxis"]);
        });
        var outputNodes = definition.GetProperty("nodes").EnumerateArray().ToArray();
        foreach (var original in nodes.OfType<JsonObject>().Where(node => node["parent"]?.GetValue<string>() != "AxisT1" ||
                     node["kind"]!.GetValue<string>() != "tool"))
        {
            var actual = outputNodes.Single(node => node.GetProperty("id").GetString() == original["id"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(original, JsonNode.Parse(actual.GetRawText())));
        }
        Assert.True(JsonNode.DeepEquals(source["submachines"],
            JsonNode.Parse(definition.GetProperty("submachines").GetRawText())));

        using var rename = JsonDocument.Parse("""
            [{"count":1,"diameter":40,"sockets":[{"id":"RenamedTool"}]}]
            """);
        Assert.Throws<McpException>(() => OsdTools.GenerateTurretRows(JsonSerializer.SerializeToElement(source),
            "AxisT1", rename.RootElement, replaceExisting: true));

        firstSocket["image"] = image.DeepClone();
        var protectedSocket = Assert.Throws<McpException>(() => OsdTools.GenerateTurretRows(
            JsonSerializer.SerializeToElement(source), "AxisT1", rows.RootElement, replaceExisting: true));
        Assert.Contains("Turret1Tool1", protectedSocket.Message);
        Assert.Contains(".image: field does not apply to tool", protectedSocket.Message);
    }
}
