using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicHarmonicsTests
{
    [Theory]
    [InlineData("""{"type":"table","points":[[-90,2],[-25,3],[15,1],[90,7]]}""")]
    [InlineData("""{"type":"polynomial","coefficients":[2,0.015,0.0007,-0.000002]}""")]
    public void HarmonicChainTracksLinearDisplacementAndPreservesOrientation(string law)
    {
        using var definition = JsonDocument.Parse($$$"""
            {"name":"Harmonic chain","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Master","kind":"rotary","parent":"Base","direction":[0,0,1],"address":"B",
                "min":-90,"max":90,"home":5,"design":-15},
              {"id":"Slide","kind":"linear","parent":"Base","direction":[0.6,0,0.8],"origin":[3,4,5],
                "min":-30,"max":30,
                "drive":{"source":"Master","law":{{{law}}},"xmlTolerance":0.2}}
            ]}
            """);
        var tree = KinematicTree.Parse(definition.RootElement);
        var reports = new Dictionary<string, KinematicHarmonicApproximation>();
        var exported = KinematicDriveExport.Expand(tree, reports);
        var report = reports["Slide"];
        var collisionTree = KinematicTree.ForCollision(definition.RootElement, out _, out _, out bool approximated);
        Assert.True(approximated);
        Assert.Equal(exported.Nodes.Select(n => n.Id), collisionTree.Nodes.Select(n => n.Id));
        Assert.NotEmpty(report.Harmonics);
        Assert.InRange(report.MaximumError, 0, 0.2);
        var xml = KinematicXml.Build(tree, definition.RootElement, "HarmonicChain", Guid.Empty);
        Assert.Single(xml.Descendants("MachineStateParameters").Single().Elements());
        Assert.Equal(1 + 3 * report.Harmonics.Length, xml.Descendants("ParameterName").Count());
        Assert.All(xml.Descendants("ParameterName"),
            parameter => Assert.Equal("MasterPos", (string?)parameter.Attribute("DefaultValue")));

        for (int i = -90; i <= 90; i++)
        {
            using var command = JsonDocument.Parse(JsonSerializer.Serialize(new { B = i }));
            var target = KinematicPoses.Solve(tree, command.RootElement).Last().World;
            var actual = KinematicPoses.Solve(collisionTree, command.RootElement).Last().World;
            double error = double.Hypot(double.Hypot(actual[3] - target[3], actual[7] - target[7]), actual[11] - target[11]);
            Assert.InRange(error, 0, report.MaximumError + 1e-10);
            foreach (int index in new[] { 0, 1, 2, 4, 5, 6, 8, 9, 10 })
                Assert.Equal(target[index], actual[index], 10);
        }

        var slide = tree.Nodes.Single(node => node.Id == "Slide");
        var master = tree.Nodes.Single(node => node.Id == "Master");
        Assert.Throws<McpException>(() => KinematicHarmonics.Fit(slide, master, 1e-12, 1));
    }
}
