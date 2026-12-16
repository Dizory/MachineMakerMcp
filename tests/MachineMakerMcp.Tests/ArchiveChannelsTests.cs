using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveChannelsTests
{
    [Fact]
    public async Task RoundTripsChannelAndCollisionExclusionWithResolvedGuids()
    {
        var folder = StepImageDirectory.CreateKinematicDraft();
        string? path = null;
        try
        {
            byte[] image = OsdMeshWriter.Encode(
                new OsdMesh([[0, 0, 0], [1, 0, 0], [0, 1, 0], [0, 0, 1]],
                    [[0, 2, 1], [0, 1, 3], [0, 3, 2], [1, 2, 3]]),
                ArchiveGraph.Identity(), "SprutCAM", [1, 1, 1], default);
            string hash = OsdTools.Hash(image);
            folder.Write("body.osd", image, hash);
            var definition = JsonNode.Parse("""
                {"name":"Synthetic channels",
                 "nodes":[
                   {"id":"Base","kind":"base"},
                   {"id":"Slide","kind":"linear","parent":"Base","address":"X","direction":[1,0,0],"min":-5,"max":5},
                   {"id":"RotaryA","kind":"rotary","parent":"Base","address":"A","direction":[1,0,0],"min":-90,"max":90},
                   {"id":"RotaryC","kind":"rotary","parent":"RotaryA","address":"C","direction":[0,0,1],"min":-180,"max":180},
                   {"id":"Tool","parent":"Slide","kind":"tool","number":1},
                   {"id":"Fixture","parent":"RotaryC","kind":"workpiece","number":1}
                 ],
                 "submachines":[
                    {"id":"Working","caption":"Working channel","toolNode":"Tool","workpieceNode":"Fixture","channel":2,
                     "xAxis":"Slide","toolAxis":"RotaryA","originG54BaseNode":"Base","originG54":[1,-2,3],
                     "approach":["X","C"],"retract":["C","X"],"inverseAutoLcs":true},
                    {"id":"Five","type":"SubMachine5x","toolNode":"Tool","workpieceNode":"Fixture","channel":2,
                     "r1Axis":"RotaryA","r2Axis":"RotaryC"},
                    {"id":"Trevisan","type":"TrevisanSubMachine","toolNode":"Tool","workpieceNode":"Fixture","channel":2,
                     "uAxis":"Slide"}
                 ],
                 "collisionPairs":[{"node1":"Base","node2":"Slide","withChildren1":false,"withChildren2":true}]
                }
                """)!;
            foreach (int i in new[] { 0, 1 })
                definition["nodes"]![i]!["image"] = JsonSerializer.SerializeToNode(new
                {
                    path = Path.Combine(folder.Path, "body.osd"), sha256 = hash
                });
            using var created = JsonDocument.Parse(await OsdTools.CreateMmaProject(default, JsonSerializer.SerializeToElement(definition),
                includeScheme: true));
            path = created.RootElement.GetProperty("path").GetString()!;
            var scheme = System.Xml.Linq.XElement.Load(created.RootElement.GetProperty("scheme").GetProperty("path").GetString()!);
            Assert.Equal("True", (string?)Assert.Single(scheme.Descendants("InverseAutoLCS")).Attribute("DefaultValue"));
            Assert.Contains(scheme.Descendants("SCType"), e => (string?)e.Attribute("Type") == "TrevisanSubMachine");
            var schemeOnly = created.RootElement.GetProperty("schemeOnly").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("submachines[0].inverseAutoLcs", schemeOnly);
            Assert.Contains("submachines[1]", schemeOnly);
            Assert.Contains("submachines[2]", schemeOnly);
            Assert.DoesNotContain("collisionPairs", schemeOnly);

            using var inspected = JsonDocument.Parse(await OsdTools.InspectMmaProject(path, default));
            var channelData = inspected.RootElement.GetProperty("project").GetProperty("channelData");
            var channel = Assert.Single(channelData.GetProperty("submachines").EnumerateArray());
            Assert.Equal("Working channel", channel.GetProperty("name").GetString());
            Assert.Equal(2, channel.GetProperty("channel").GetInt32());
            Assert.Equal("X;C", channel.GetProperty("approach").GetString());
            Assert.Equal("C;X", channel.GetProperty("retract").GetString());
            var links = channel.GetProperty("links");
            Assert.Equal("Tool", links.GetProperty("ToolNode").GetProperty("name").GetString());
            Assert.Equal("connector", links.GetProperty("WrkNode").GetProperty("kind").GetString());
            Assert.Equal("Slide", links.GetProperty("XAxisID").GetProperty("name").GetString());
            Assert.Equal("Base", links.GetProperty("OriginG54BaseNode").GetProperty("name").GetString());
            Assert.Equal(new double[] { 1, -2, 3 }, channel.GetProperty("originG54").GetProperty("translation").Deserialize<double[]>());
            var collision = Assert.Single(channelData.GetProperty("collisionPairs").EnumerateArray());
            Assert.Equal("Base", collision.GetProperty("node1").GetProperty("name").GetString());
            Assert.Equal("Slide", collision.GetProperty("node2").GetProperty("name").GetString());
            Assert.False(collision.GetProperty("withChildren1").GetBoolean());
            Assert.True(collision.GetProperty("withChildren2").GetBoolean());
        }
        finally
        {
            if (path != null) Directory.Delete(Path.GetDirectoryName(path)!, true);
            folder.Cleanup();
        }
    }

    [Fact]
    public async Task ResolvesSwissChannelByPhysicalRolesAndTypedHolders()
    {
        var definition = JsonSerializer.Deserialize<JsonElement>("""
            {"name":"Synthetic Swiss channel","swiss":{
               "layout":"JSL","maxD":30,"maxZ":100,"thickness":10,
               "axes":{"X1":{"min":-10,"max":10},"Y1":{"min":-10,"max":10},
                       "X2":{"min":-10,"max":10},"Z1":{"min":-10,"max":10},"C1":{"min":-180,"max":180},
                       "Z2":{"min":0,"max":100},"C2":{"min":-180,"max":180}},
               "tools":[{"group":"LatheTools","slot":4,"number":14,"origin":[3,4,5]}]},
             "toolChange":{"positions":{"X1":0,"Y1":0}},
             "submachines":[{"id":"Front","channel":1,"toolNode":"LatheToolsTool4","workpieceNode":"MainSpindle",
                             "xAxis":"AxisY1","yAxis":"AxisX1","zAxis":"AxisZ1"}]}
            """);
        using var created = JsonDocument.Parse(await OsdTools.CreateMmaProject(default, definition));
        string path = created.RootElement.GetProperty("path").GetString()!;
        try
        {
            using var inspected = JsonDocument.Parse(await OsdTools.InspectMmaProject(path, default));
            var channelData = inspected.RootElement.GetProperty("project").GetProperty("channelData");
            var channel = Assert.Single(channelData.GetProperty("submachines").EnumerateArray());
            var links = channel.GetProperty("links");
            Assert.Equal("LatheToolsTool4", links.GetProperty("ToolNode").GetProperty("name").GetString());
            Assert.Equal("node", links.GetProperty("ToolNode").GetProperty("kind").GetString());
            Assert.Equal("MainSpindle", links.GetProperty("WrkNode").GetProperty("name").GetString());
            Assert.Equal("X1", links.GetProperty("XAxisID").GetProperty("name").GetString());
            Assert.Equal("Y1", links.GetProperty("YAxisID").GetProperty("name").GetString());
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }
}
