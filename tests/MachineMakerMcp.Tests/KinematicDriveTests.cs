using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicDriveTests
{
    [Fact]
    public void CompilesCascadedDriveAndUsesOneCommandForEveryJoint()
    {
        using var definition = JsonDocument.Parse("""
            {"name":"Drive test","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Mirror","kind":"rotary","parent":"Base","direction":[0,0,1],"min":-170,"max":10,
                "drive":{"source":"Primary","ratio":-2,"offset":10}},
              {"id":"Secondary","kind":"rotary","parent":"Mirror","direction":[0,0,1],"min":-125,"max":-35,
                "drive":{"source":"Mirror","ratio":0.5,"offset":-40}},
              {"id":"Primary","kind":"rotary","parent":"Base","direction":[0,0,1],"address":"B",
                "min":0,"max":90,"home":20,"design":10}
            ]}
            """);
        var input = definition.RootElement;
        var tree = KinematicTree.Parse(input);
        var xml = KinematicXml.Build(tree, input, "DriveTest", Guid.Empty);
        var state = Assert.Single(xml.Descendants("MachineStateParameters")).Elements();
        Assert.Equal("PrimaryPos", (string?)Assert.Single(state).Attribute("ID"));
        var followers = xml.Descendants("SCType").Where(x => (string?)x.Attribute("ID") is "Mirror" or "Secondary").ToArray();
        Assert.Equal(2, followers.Length);
        Assert.All(followers, joint => Assert.Equal("PrimaryPos", Value(joint, "ParameterName")));
        Assert.Equal(new[] { "-2", "-1" }, followers.Select(j => Value(j, "Scale")));

        using var positions = JsonDocument.Parse("""{"B":40}""");
        var poses = KinematicPoses.Solve(tree, positions.RootElement).ToDictionary(p => p.Node.Id);
        Assert.Equal(-70d, poses["Mirror"].Position);
        Assert.Equal(-75d, poses["Secondary"].Position);
        Assert.Equal(-30d, poses["Secondary"].Displacement);
        Assert.Equal(-55d, poses["Secondary"].Node.Home);
        Assert.Equal(-45d, poses["Secondary"].Node.Design);
        Assert.Equal(-1d, poses["Secondary"].World[4], 12);

        using var conflict = JsonDocument.Parse("""{"B":40,"Mirror":-70}""");
        Assert.Throws<McpException>(() => KinematicPoses.Solve(tree, conflict.RootElement).ToArray());

        static string? Value(XElement element, string name) =>
            (string?)element.Element(name)?.Attribute("DefaultValue");
    }
}
