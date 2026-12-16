using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicNativeExpressionTests
{
    [Fact]
    public void ExportsAProvableAffineFollowerAndAHarmonicSlideWithoutTolerance()
    {
        const string definition = """
            {"name":"Expression drives","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Master","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X",
               "min":-60,"max":60,"home":20,"design":0},
              {"id":"Affine","kind":"rotary","parent":"Master","direction":[0,0,1],"min":-100,"max":140,
               "drive":{"source":"Master","law":{"type":"expression","expression":"(3*x+x)/4+20"}}},
              {"id":"Slide","kind":"linear","parent":"Affine","origin":[10,2,3],"direction":[0,1,0],"min":-100,"max":100,
               "drive":{"source":"Master","law":{"type":"expression","expression":"x/2 + 4*sin(pi*x/180) + 2*cos(-pi*x/180) + 6*sin(pi*x/90-pi/2)"}}}
            ]}
            """;
        using var document = JsonDocument.Parse(definition);
        var tree = KinematicTree.Parse(document.RootElement);
        var exported = KinematicDriveExport.Expand(tree);
        Assert.Equal(1d, exported.Nodes.Single(node => node.Id == "Affine").XmlScale);
        Assert.Equal(0.5, exported.Nodes.Single(node => node.Id == "Slide").XmlScale);
        Assert.Equal(6, exported.Nodes.Count(node => node.Id.StartsWith("SlideCrank", StringComparison.Ordinal)));
        foreach (double x in new[] { -60d, -13.25, 0, 20, 42.5, 60 })
        {
            var commands = JsonSerializer.SerializeToElement(new { X = x });
            var expected = KinematicPoses.Solve(tree, commands).Last().World;
            var actual = KinematicPoses.Solve(exported, commands).Last().World;
            Assert.Equal(expected.Length, actual.Length);
            for (int i = 0; i < expected.Length; i++) Assert.Equal(expected[i], actual[i], 11);
        }

        using var unsupported = JsonDocument.Parse(definition.Replace("pi*x/90-pi/2", "pi*x/90-pi/4"));
        var error = Assert.Throws<McpException>(() => KinematicDriveExport.Expand(KinematicTree.Parse(unsupported.RootElement)));
        Assert.StartsWith("KINEMATIC_DRIVE_XML_UNSUPPORTED", error.Message);
    }
}
