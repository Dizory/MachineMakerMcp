using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicToolBlockTests
{
    [Fact]
    public async Task MountsAGridOnATurretAndARowOnASwissSlide()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var source = JsonDocument.Parse("""
            {"name":"Synthetic lathe","group":"Swiss","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Feed","kind":"linear","parent":"Base","origin":[100,0,0],"address":"X2",
               "direction":[1,0,0],"min":0,"max":100,"channel":2},
              {"id":"Head","kind":"rotary","parent":"Feed","address":"T2","direction":[0,0,1],
               "stations":4,"channel":2},
              {"id":"Plate","kind":"fixed","parent":"Head","origin":[0,20,0]},
              {"id":"Existing","kind":"tool","parent":"Feed","number":10,"channel":2}
            ]}
            """);
        using var block = JsonDocument.Parse("""
            {"id":"Block","parent":"Plate","origin":[5,0,10],"rotation":[0,0,90],"firstNumber":10,
             "grid":{"columns":2,"rows":2,"origin":[2,0,0],"columnStep":[20,0,0],"rowStep":[0,10,0],
                     "rotation":[0,90,0]},
             "selection":{"axis":"Head","index":1},
             "holders":{"holderClass":"TLatheCutterHolder","toolType":"LatheCutter","xAxis":"Feed"},
             "sockets":[{"id":"AxialDrill","column":1,"number":12,"offset":[0,0,5],"rotation":[0,0,0],
                         "toolType":"MillTool","index":2}],
             "body":{"center":[0,0,-5],"size":[50,20,10]}}
            """);
        using var generated = JsonDocument.Parse(await OsdTools.GenerateToolBlock(source.RootElement, block.RootElement));
        var definition = generated.RootElement.GetProperty("definition");
        var mount = definition.GetProperty("nodes").EnumerateArray()
            .Single(node => node.GetProperty("id").GetString() == "Block");
        string body = mount.GetProperty("image").GetProperty("path").GetString()!;
        try
        {
            var tree = KinematicTree.ForPreview(definition, out var xml);
            var tools = tree.Nodes.Where(node => node.Parent == "Block").ToArray();
            Assert.Equal(new[] { 11, 12, 13, 14 }, tools.Select(tool => tool.Number));
            Assert.Equal(new[] { 1d, 2d, 1d, 1d }, tools.Select(tool => tool.ToolAxisValue!.Value));
            Assert.All(tools, tool =>
            {
                Assert.Equal(2, tool.Channel);
                Assert.Equal("Feed", tool.FeedAxes["xAxis"]);
                Assert.Equal("Head", tool.ToolAxis);
            });
            Assert.Equal("TLatheCutterHolder", tools[0].HolderClass);
            Assert.Equal("MillTool", tools[1].ToolType);
            Assert.Equal(new double[] { 22, 0, 5 }, tools[1].Origin);
            Assert.Equal(new double[] { 2, 10, 0 }, tools[2].Origin);
            var holder = xml.Descendants("SCType").Single(node => (string?)node.Attribute("ID") == "AxialDrill");
            Assert.Equal("Head", (string?)holder.Element("ToolAxisID")?.Attribute("DefaultValue"));
            Assert.Equal("2", (string?)holder.Element("ToolAxisValue")?.Attribute("DefaultValue"));

            var commands = JsonSerializer.SerializeToElement(new { X2 = 4, T2 = 1 });
            var poses = KinematicPoses.Solve(tree, commands).ToDictionary(pose => pose.Node.Id);
            var radial = poses["BlockSocket11"].World;
            Assert.Equal(82d, radial[3], 8);
            Assert.Equal(5d, radial[7], 8);
            Assert.Equal(10d, radial[11], 8);
            Assert.Equal(-1d, radial[2], 8);
            Assert.Equal(1d, poses["AxialDrill"].World[10], 8);

            byte[] bytes = File.ReadAllBytes(body);
            var image = tree.Nodes.Single(node => node.Id == "Block").Image!;
            Assert.Equal(OsdTools.Hash(bytes), image.Sha256);
            var mesh = OsdExchange.Read(bytes, CancellationToken.None, out _);
            Assert.Equal(new double[] { -25, -10, -10 }, mesh.min);
            Assert.Equal(new double[] { 25, 10, 0 }, mesh.max);

            using var gang = JsonDocument.Parse("""
                {"id":"Gang","parent":"Feed","grid":{"columns":2,"columnStep":[0,0,30]},
                 "holders":{"applications":["MillTool"],"xAxis":"Feed"}}
                """);
            using var fixedBlock = JsonDocument.Parse(await OsdTools.GenerateToolBlock(definition, gang.RootElement));
            var fixedTools = KinematicTree.ForPreview(fixedBlock.RootElement.GetProperty("definition")).Nodes
                .Where(node => node.Parent == "Gang").ToArray();
            Assert.Equal(new[] { 15, 16 }, fixedTools.Select(tool => tool.Number));
            Assert.All(fixedTools, tool => Assert.Null(tool.ToolAxis));
            Assert.Equal(new double[] { 0, 0, 30 }, fixedTools[1].Origin);

            var invalid = JsonSerializer.SerializeToElement(new
            {
                id = "Invalid", parent = "Plate", grid = new { columns = 1 }, selection = new { axis = "Head", index = 4 }
            });
            var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.GenerateToolBlock(definition, invalid));
            Assert.Contains("block.selection.index", error.Message);
        }
        finally
        {
            File.Delete(body);
            Directory.Delete(Path.GetDirectoryName(body)!);
        }
    }
}
