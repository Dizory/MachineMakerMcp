using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp.Tests;

public sealed class KinematicMultiHeadTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MountsFixedAndManualTiltModulesOnX1(bool native)
    {
        using var machine = JsonDocument.Parse("""
            {"name":"Synthetic head fixture","group":"MillTurn","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Slide","kind":"linear","parent":"Base","address":"X1","channel":2,
               "direction":[1,0,0],"min":0,"max":100}
            ]}
            """);
        using var head = JsonDocument.Parse("""
            {"id":"HeadBase","parent":"Slide","origin":[10,0,0],
             "body":{"size":[20,10,8]},
             "modules":[
               {"id":"FixedSide","origin":[0,-10,0],"sockets":[
                 {"id":"FixedTool","number":11,"origin":[0,0,8],"xAxis":"Slide"}]},
               {"id":"TiltSide","origin":[0,10,0],"tilt":{
                 "id":"Pivot","address":"B","direction":[0,1,0],"min":0,"max":90},
                "body":{"size":[8,6,4],"center":[0,0,2]},
                "sockets":[{"id":"TiltTool","number":19,"origin":[0,0,10],"xAxis":"Slide"}]}
             ]}
            """);
        var input = JsonNode.Parse(head.RootElement.GetRawText())!.AsObject();
        input["native"] = native;
        using var output = JsonDocument.Parse(await OsdTools.GenerateMultiHead(machine.RootElement, JsonSerializer.SerializeToElement(input)));
        var definition = output.RootElement.GetProperty("definition");
        var tree = KinematicTree.ForPreview(definition, out var xml);
        var bodyPaths = tree.Nodes.Where(node => node.Image != null).Select(node => node.Image!.Path).ToArray();
        try
        {
            var parameter = xml.Descendants("SCType").Single(node => (string?)node.Attribute("ID") == "PivotPos");
            Assert.Equal("B", (string?)parameter.Element("Address")?.Attribute("DefaultValue"));
            Assert.Equal("Manual", (string?)parameter.Element("AxisControl")?.Attribute("DefaultValue"));
            Assert.Equal("0", (string?)parameter.Element("Min")?.Attribute("DefaultValue"));
            Assert.Equal("90", (string?)parameter.Element("Max")?.Attribute("DefaultValue"));
            Assert.Equal("Slide", tree.Nodes.Single(node => node.Id == (native ? "HeadBaseMount" : "HeadBase")).Parent);
            Assert.Equal("True", (string?)xml.Descendants("SCType").Single(node =>
                (string?)node.Attribute("ID") == (native ? "HeadBaseBlock" : "HeadBase")).Attribute("IsMultiToolBlockNode"));
            Assert.Equal("True", (string?)xml.Descendants("SCType").Single(node =>
                (string?)node.Attribute("ID") == "TiltSide").Attribute("IsToolBlockNode"));
            var tilt = tree.Nodes.Single(node => node.Id == "TiltTool");
            Assert.Equal(19, tilt.Number);
            Assert.Equal(2, tilt.Channel);
            Assert.Equal("Pivot", tilt.Parent);
            Assert.Null(tilt.ToolAxis);

            var start = KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(new { X1 = 7, B = 0 }))
                .ToDictionary(pose => pose.Node.Id, pose => pose.World);
            var tilted = KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(new { X1 = 7, B = 90 }))
                .ToDictionary(pose => pose.Node.Id, pose => pose.World);
            Assert.Equal(start["FixedTool"], tilted["FixedTool"]);
            Assert.Equal(17d, start["TiltTool"][3], 8);
            Assert.Equal(27d, tilted["TiltTool"][3], 8);
            Assert.Equal(0d, tilted["TiltTool"][11], 8);
            var image = tree.Nodes.Single(node => node.Id == "Pivot").Image!;
            byte[] bytes = File.ReadAllBytes(image.Path);
            Assert.Equal(image.Sha256, OsdTools.Hash(bytes));
            var mesh = OsdExchange.Read(bytes, CancellationToken.None, out _);
            Assert.Equal(new double[] { -4, -3, 0 }, mesh.min);
            Assert.Equal(new double[] { 4, 3, 4 }, mesh.max);
            if (native)
            {
                var mount = xml.Descendants("SCType").Single(node => (string?)node.Attribute("ID") == "HeadBase");
                Assert.Equal("HeadBase", (string?)mount.Parent?.Attribute("SelectorMehansismBaseIDs"));
                Assert.Equal("MultiToolHead", (string?)mount.Elements("SCType").Single(node =>
                    (string?)node.Attribute("ID") == "MechanismType").Attribute("DefaultValue"));
                using var draft = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(definition, editorReady: true));
                string path = draft.RootElement.GetProperty("path").GetString()!;
                try
                {
                    using var reopened = JsonDocument.Parse(await OsdTools.ReopenKinematicDraft(path,
                        draft.RootElement.GetProperty("sourceSha256").GetString()!));
                    Assert.Equal(2, reopened.RootElement.GetProperty("report").GetProperty("images").GetInt32());
                }
                finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
            }
        }
        finally
        {
            foreach (string path in bodyPaths) File.Delete(path);
            Directory.Delete(Path.GetDirectoryName(bodyPaths[0])!);
        }
    }
}
