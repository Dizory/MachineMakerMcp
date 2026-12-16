using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class PalletizingExtraAxisTests
{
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
              },
              "extraAxes":[
                {"attachTo":"RobotBase","point":[0,5,0],"direction":[0,0,1],"min":-90,"max":90,"address":"E1"},
                {"attachTo":"Joint2","point":[5,0,0],"invertDirection":true}
              ]
            }
            """);
        return JsonSerializer.Deserialize<JsonElement>(OsdTools.GenerateSpecializedRobotLayout("Pallet extra", "Palletizing", setup.RootElement));
    }

    [Fact]
    public async Task ExtraAxesPreserveNativeReferences()
    {
        var archive = Layout().GetProperty("archiveArguments").GetProperty("definition");
        var built = await ArchiveGraph.Build(archive, false, CancellationToken.None, includeScheme: true);
        Assert.Equal(5, built.Sources[0].Draft!.Value.GetProperty("axes").GetInt32());
        var graph = built.Root;
        var extraAxes = graph.Elements().Single(node => node.Name.LocalName == "ExtraAxes").Elements().ToArray();
        Assert.Equal(2, extraAxes.Length);
        Assert.All(extraAxes, extra => Assert.Contains(extra.Elements(), item => item.Name.LocalName == "AttachedToNode"));
        Assert.Equal("true", extraAxes[1].Elements().Single(node => node.Name.LocalName == "InvertDirection").Value);
        Assert.Contains(extraAxes[1].Elements().Single(node => node.Name.LocalName == "CompensationNode").Attributes(),
            attribute => attribute.Name.LocalName == "Ref");

    }

    [Fact]
    public void ExtraAxesCancelPivotTranslationInTheDraft()
    {
        var draft = Layout().GetProperty("draftArguments").GetProperty("definition");
        using var preview = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(draft,
            JsonSerializer.SerializeToElement(new { A2 = 90, E1 = 30 })));
        var pose = preview.RootElement.GetProperty("nodes").EnumerateArray()
            .Single(node => node.GetProperty("id").GetString() == "ExtraAxis2Inverted").GetProperty("worldMatrix");
        Assert.Equal(5, pose[3].GetDouble(), 9);
        Assert.Equal(0, pose[7].GetDouble(), 9);
        Assert.Equal(-1, pose[0].GetDouble(), 9);
        Assert.Equal(-1, pose[5].GetDouble(), 9);
    }
}
