using System.Text.Json;

namespace MachineMakerMcp.Tests;

public class KinematicCellTests
{
    [Fact]
    public async Task MountsPositionerOntoRailAndPreservesAssetsAndSelector()
    {
        using var rail = JsonDocument.Parse("""
            {"name":"Rail","nodes":[{"id":"Base","kind":"base"},
            {"id":"Rail","parent":"Base","kind":"linear","address":"X","direction":[1,0,0],"min":-100,"max":100},
            {"id":"Socket","parent":"Rail","kind":"fixed","origin":[10,20,30],"rotation":[0,0,90]}]}
            """);
        using var setup = JsonDocument.Parse("""
            {"dimensions":{"baseSize":[80,80,40],"tableDiameter":65,"tableThickness":10},
             "table":{"address":"C","min":-180,"max":180},"holder":{"number":1}}
            """);
        using var positioner = JsonDocument.Parse(OsdTools.GenerateWorkpiecePositioner(
            setup.RootElement, origin: [4, 5, 6], rotation: [15, 30, 45], removable: true));
        var input = JsonSerializer.SerializeToElement(new object[]
        {
            new { @namespace = "rail", definition = rail.RootElement, addresses = new { X = "E1" } },
            new { @namespace = "table", definition = positioner.RootElement.GetProperty("draftArguments").GetProperty("definition"),
                parent = "rail_Socket", mount = "PositionerMount", origin = new[] { 2, 0, 0 }, addresses = new { C = "C2" } }
        });
        using var assembled = JsonDocument.Parse(OsdTools.AssembleKinematicCell("Cell", "Milling", input));
        var definition = assembled.RootElement.GetProperty("draftArguments").GetProperty("definition");
        Assert.Equal("table_Positioner", definition.GetProperty("equipment")[0].GetProperty("activeNode").GetString());
        var commands = JsonSerializer.SerializeToElement(new { E1 = 7, C2 = 30 });
        using var preview = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(definition, commands));

        var tree = KinematicTree.ForPreview(definition);
        var poses = KinematicPoses.Solve(tree, commands).ToDictionary(p => p.Node.Id, p => p.World);
        Assert.Equal(17, poses["table_PositionerMount"][3], 8);
        Assert.Equal(22, poses["table_PositionerMount"][7], 8);
        Assert.Equal(30, poses["table_PositionerMount"][11], 8);
        for (int i = 0; i < 12; i++)
            if (i is not (3 or 7 or 11))
                Assert.Equal(poses["rail_Socket"][i], poses["table_PositionerMount"][i], 8);

        using var draft = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(definition));
        Assert.Equal(2, draft.RootElement.GetProperty("axes").GetInt32());
        Assert.Equal(2, draft.RootElement.GetProperty("images").GetArrayLength());
    }
}
