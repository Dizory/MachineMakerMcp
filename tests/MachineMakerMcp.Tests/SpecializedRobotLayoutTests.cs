using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class SpecializedRobotLayoutTests
{
    [Theory]
    [InlineData("Robot6AxesHeavyDuty", "Joint2_1", "Joint3")]
    [InlineData("Robot6AxesFlexibleHeavyDuty", "Joint1", "Joint2")]
    public async Task HeavyDutyGraphRetainsAuxiliaryParentAndDrivenSource(string robotClass, string parent, string source)
    {
        var setup = JsonSerializer.SerializeToElement(new
        {
            joints = Enumerable.Range(0, 6).Select(i => new { point = new[] { i * 10, 0, 0 },
                direction = new[] { 0, 0, 1 }, min = -90, max = 90 }),
            flange = new { point = new[] { 60, 0, 0 } },
            links = new { joint21 = new { point = new[] { 15, 5, 0 } }, joint22 = new { point = new[] { 20, 5, 0 } } }
        });
        var layout = JsonSerializer.Deserialize<JsonElement>(OsdTools.GenerateSpecializedRobotLayout("Heavy", robotClass, setup));
        var input = layout.GetProperty("archiveArguments").GetProperty("definition");
        var built = await ArchiveGraph.Build(input, false, default, includeScheme: true);
        Assert.EndsWith(robotClass, built.Root.Attributes().Single(a => a.Name.LocalName == "type").Value);
        Assert.Equal(6, built.Sources[0].Draft!.Value.GetProperty("axes").GetInt32());
        var linked = built.Sources[0].PreviewTree().Nodes.Single(n => n.Id == "Joint2_2");
        Assert.Equal(parent, linked.Parent);
        Assert.Equal(source, linked.Drive!.Source);
    }

    private static JsonElement Layout()
    {
        using var setup = JsonDocument.Parse("""
            {
              "joints":[
                {"point":[0,0,0],"direction":[0,0,1],"min":-180,"max":180},
                {"point":[0,0,0],"direction":[0,0,1],"min":-90,"max":90},
                {"point":[10,0,0],"direction":[0,0,1],"min":-90,"max":90},
                {"point":[25,0,0],"direction":[0,0,1],"min":-180,"max":180}
              ],
              "flange":{"point":[30,0,0]},
              "links":{
                "horizontalYoke":{"point":[0,0,0]},
                "horizontalLock":{"point":[20,0,0]}
              }
            }
            """);
        return JsonSerializer.Deserialize<JsonElement>(OsdTools.GenerateSpecializedRobotLayout("Pallet unit", "Palletizing", setup.RootElement));
    }

    [Fact]
    public async Task PalletizingExportsItsNativeGraph()
    {
        var archive = Layout().GetProperty("archiveArguments").GetProperty("definition");
        var built = await ArchiveGraph.Build(archive, false, CancellationToken.None, includeScheme: true);
        var graph = built.Root;
        Assert.Equal(4, built.Sources[0].Draft!.Value.GetProperty("axes").GetInt32());
        var scheme = System.Xml.Linq.XElement.Parse(System.Text.Encoding.UTF8.GetString(built.Sources[0].CompiledScheme!).TrimStart('\uFEFF'));
        Assert.DoesNotContain(scheme.Descendants("Address"), n => ((string?)n.Attribute("DefaultValue"))?.StartsWith("Aux") == true);
        Assert.Contains("Palletizing", graph.Attributes().Single(a => a.Name.LocalName == "type").Value);
        Assert.Contains(graph.Elements(), n => n.Name.LocalName == "HorizontalLock_J3");
        Assert.Contains(graph.Elements(), n => n.Name.LocalName == "HorizontalLockYoke_J2");
        Assert.Contains(graph.Elements(), n => n.Name.LocalName == "ExtraAxes");
    }

    [Fact]
    public void CompensatesTheFlangeInTheXmlTree()
    {
        var draft = Layout().GetProperty("draftArguments").GetProperty("definition");
        using var preview = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(draft,
            JsonSerializer.SerializeToElement(new { A2 = 90 })));
        var flange = preview.RootElement.GetProperty("nodes").EnumerateArray()
            .Single(node => node.GetProperty("id").GetString() == "Flange").GetProperty("worldMatrix");
        Assert.Equal(20, flange[3].GetDouble(), 9);
        Assert.Equal(10, flange[7].GetDouble(), 9);
        Assert.Equal(1, flange[0].GetDouble(), 9);
        Assert.Equal(1, flange[5].GetDouble(), 9);
    }
}
