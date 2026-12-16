using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class PalletizingNestedExtraAxisTests
{
    [Fact]
    public async Task ExtraAxesCanFollowHorizontalLockAndUseExplicitCompensationInAChain()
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
                {"attachTo":"HorizontalLock_J3","point":[22,0,0],"compensation":"Joint2"},
                {"attachTo":"ExtraAxis1","point":[25,0,0],"compensation":"ExtraAxis1"},
                {"attachTo":"ExtraAxis2","point":[25,0,0],"compensation":"HorizontalLock_J3"}
              ]
            }
            """);
        using var layout = JsonDocument.Parse(OsdTools.GenerateSpecializedRobotLayout("Pallet extra chain", "Palletizing", setup.RootElement));
        var archive = layout.RootElement.GetProperty("archiveArguments").GetProperty("definition");
        var graph = (await ArchiveGraph.Build(archive, false, CancellationToken.None)).Root;
        var extraAxes = graph.Elements().Single(node => node.Name.LocalName == "ExtraAxes").Elements().ToArray();
        Assert.Equal(3, extraAxes.Length);
        Assert.All(extraAxes, extra => Assert.Contains(extra.Elements().Single(node => node.Name.LocalName == "CompensationNode")
            .Attributes(), attribute => attribute.Name.LocalName == "Ref"));

        var draft = layout.RootElement.GetProperty("draftArguments").GetProperty("definition");
        using var preview = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(draft,
            JsonSerializer.SerializeToElement(new { A2 = 90 })));
        var pose = preview.RootElement.GetProperty("nodes").EnumerateArray()
            .Single(node => node.GetProperty("id").GetString() == "ExtraAxis3CompLock").GetProperty("worldMatrix");
        Assert.Equal(12, pose[3].GetDouble(), 9);
        Assert.Equal(13, pose[7].GetDouble(), 9);
        Assert.Equal(1, pose[4].GetDouble(), 9);
    }
}
