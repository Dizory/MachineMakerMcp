using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicNonlinearTests
{
    [Fact]
    public void CrankMatchesSlideAndInteriorContactIsNotMissed()
    {
        using var document = JsonDocument.Parse("""
            {"name":"Sine mill","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Rot","kind":"rotary","parent":"Base","direction":[0,0,1],"address":"C","min":-15,"max":75,"design":-15,"home":-15},
              {"id":"Ram","kind":"linear","parent":"Base","direction":[1,0,0],"min":2,"max":12,"drive":{"source":"Rot","law":{"type":"sine","frequency":2,"phaseDeg":30,"amplitude":10,"offset":2}}},
              {"id":"Stop","kind":"fixed","parent":"Base","origin":[10,0,0]}
            ]}
            """);
        var input = document.RootElement;
        var tree = KinematicTree.ForPreview(input);
        var expanded = KinematicDriveExport.Expand(tree);
        var xml = KinematicXml.Build(tree, input, "Crank", Guid.Empty);
        Assert.Equal(4, xml.Descendants("ParameterName").Count());
        Assert.All(xml.Descendants("ParameterName"), n => Assert.Equal("RotPos", (string?)n.Attribute("DefaultValue")));
        var command = JsonSerializer.SerializeToElement(new { C = 30 });
        var ram = KinematicPoses.Solve(tree, command).Single(p => p.Node.Id == "Ram");
        var actual = KinematicPoses.Solve(expanded, command).Single(p => p.Node.Id == "Ram");
        Assert.Equal(12d, ram.Position!.Value, 10);
        Assert.Equal(10d, ram.World[3], 10);
        for (int i = 0; i < 16; i++) Assert.Equal(ram.World[i], actual.World[i], 10);

        var hull = new HullContact.Hull([[0,0,0],[1,0,0],[0,1,0],[0,0,1]],
            [[0,2,1],[0,1,3],[0,3,2],[1,2,3]]);
        double[] identity = [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1];
        var endpoints = new List<SwissTools.ContactPose>();
        long work = 1_000_000;
        foreach (int c in new[] { -15, 75 })
        {
            var poses = KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(new { C = c }))
                .ToDictionary(p => p.Node.Id);
            var end = SwissTools.MeasureContactFrame([hull], [hull], new(poses["Ram"].World, poses["Stop"].World),
                0.001, default, ref work);
            Assert.Equal("separated", end.Status);
            endpoints.Add(end);
        }
        var result = KinematicSweep.Check(tree, ram.Node, tree.Nodes.Single(n => n.Id == "Stop"),
            identity, identity, [hull], [hull], [new() { ["Rot"] = -15 }, new() { ["Rot"] = 75 }],
            endpoints, 0.001, 33, work, default);
        var segment = Assert.Single(result.Segments);
        Assert.Equal("boundedNonlinear", segment.Method);
        Assert.Equal("overlap", segment.Status);
        Assert.Equal(0.5, segment.WitnessFraction);
    }

    [Fact]
    public void TableCascadeNeedsExplicitExternalCoordinatesForXml()
    {
        const string definition = """
          {"name":"Table","nodes":[
            {"id":"Base","kind":"base"},
            {"id":"Slide","kind":"linear","parent":"Base","address":"X","direction":[1,0,0],"min":0,"max":2},
            {"id":"Out","kind":"linear","parent":"Base","direction":[0,1,0],"min":0,"max":4,
             "drive":{"source":"Slide","law":{"type":"table","points":[[0,0],[1,4],[2,0]]}}},
            {"id":"Mirror","kind":"linear","parent":"Base","direction":[0,1,0],"min":-8,"max":0,
             "drive":{"source":"Out","ratio":-2,"outputAddress":"W"}}]}
          """;
        using var input = JsonDocument.Parse(definition);
        var tree = KinematicTree.ForPreview(input.RootElement);
        Assert.Throws<McpException>(() => KinematicXml.Build(tree, input.RootElement, "Table", Guid.Empty));
        Assert.Throws<McpException>(() => KinematicTree.Parse(JsonDocument.Parse(
            definition.Replace("\"max\":4", "\"max\":3")).RootElement));
        using var external = JsonDocument.Parse(definition.Replace("\"source\":\"Slide\"",
            "\"source\":\"Slide\",\"outputAddress\":\"U\""));
        var result = JsonSerializer.Deserialize<JsonElement>(OsdTools.PreviewMachineKinematics(external.RootElement,
            JsonSerializer.SerializeToElement(new { X = 1 })));
        Assert.Equal(-8, result.GetProperty("axisPositions").GetProperty("W").GetDouble());
        var xml = KinematicXml.Build(KinematicTree.Parse(external.RootElement), external.RootElement, "Table", Guid.Empty);
        Assert.Equal(new[] { "X","U","W" }, xml.Descendants("Address").Select(e => (string?)e.Attribute("DefaultValue")));
    }
}
