using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicNativeAffineTests
{
    [Fact]
    public void ExportsOnlyCertifiedAffineMotionOverTheWholeSourceTravel()
    {
        const string definition = """
            {"name":"Affine drive","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Master","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X",
               "min":0,"max":4,"home":0,"design":1},
              {"id":"Polynomial","kind":"linear","parent":"Master","direction":[0,1,0],"min":0,"max":20,
               "drive":{"source":"Master","law":{"type":"polynomial","coefficients":[2,2,0,0]}}},
              {"id":"Table","kind":"linear","parent":"Polynomial","direction":[0,0,1],"min":-8,"max":20,
               "drive":{"source":"Polynomial","law":{"type":"table","points":[[0,8],[2,4],[4,2],[10,-4],[11,-8]]}}},
              {"id":"Ratio","kind":"linear","parent":"Table","direction":[1,0,0],"min":-10,"max":30,
               "drive":{"source":"Table","ratio":-2,"offset":3}},
              {"id":"Constant","kind":"linear","parent":"Ratio","direction":[0,1,0],"min":0,"max":20,
               "drive":{"source":"Ratio","law":{"type":"polynomial","coefficients":[12]}}}
            ]}
            """;
        using var input = JsonDocument.Parse(definition);
        var tree = KinematicTree.Parse(input.RootElement);
        var exported = KinematicDriveExport.Expand(tree);
        Assert.Equal(tree.Nodes.Select(n => n.Id), exported.Nodes.Select(n => n.Id));
        Assert.Equal(new double[] { 2, -2, 4 }, exported.Nodes.Where(n => n.Drive != null).Select(n => n.XmlScale));
        Assert.Equal("fixed", exported.Nodes.Single(n => n.Id == "Constant").Kind);
        var xml = KinematicXml.Build(tree, input.RootElement, "NativeAffine", Guid.Empty);
        Assert.Single(xml.Descendants("MachineStateParameters").Single().Elements());
        foreach (var follower in exported.Nodes.Where(n => n.Drive != null))
        {
            var authored = tree.Nodes.Single(n => n.Id == follower.Id);
            Assert.Equal(authored.Displacement(3.25), follower.Displacement(3.25), 12);
        }

        using var kinked = JsonDocument.Parse(definition.Replace("[4,2]", "[4,2.000000000000001]"));
        Assert.StartsWith("KINEMATIC_DRIVE_XML_UNSUPPORTED",
            Assert.Throws<McpException>(() => KinematicDriveExport.Expand(KinematicTree.Parse(kinked.RootElement))).Message);
    }

    [Fact]
    public void RejectsNativeScaleWhenTheAuthoredOffsetErasesTravel()
    {
        const string definition = """
            {"name":"Rounded travel","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Master","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X",
               "min":0,"max":1,"home":0,"design":0},
              {"id":"Follower","kind":"linear","parent":"Master","direction":[0,1,0],"min":0,"max":1e21,
               "drive":{"source":"Master","law":{"type":"polynomial","coefficients":[1e20,1]}}}
            ]}
            """;
        using var input = JsonDocument.Parse(definition);
        var tree = KinematicTree.Parse(input.RootElement);
        var leader = tree.Nodes.Single(n => n.Id == "Master");
        var follower = tree.Nodes.Single(n => n.Id == "Follower");
        Assert.Equal(0d, follower.Displacement(1));
        Assert.False(KinematicDriveExport.TryNativeAffine(follower, leader, out _));
        Assert.StartsWith("KINEMATIC_DRIVE_XML_UNSUPPORTED",
            Assert.Throws<McpException>(() => KinematicDriveExport.Expand(tree)).Message);
    }
}
