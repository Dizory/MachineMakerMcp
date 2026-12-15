using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicHarmonicsTests
{
    [Theory]
    [InlineData("linear", "X", "")]
    [InlineData("linear", "X", ",\"xmlTolerance\":0.000001")]
    [InlineData("rotary", "B", "")]
    public void DirectSineUsesOneSharedParameter(string masterKind, string address, string tolerance)
    {
        using var definition = JsonDocument.Parse($$$"""
            {"name":"Sine linkage","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Master","kind":"{{{masterKind}}}","parent":"Base","direction":[0,0,1],
               "address":"{{{address}}}","min":-60,"max":60,"design":10},
              {"id":"Slide","kind":"linear","parent":"Base","direction":[1,0,0],"min":-2,"max":2,
               "drive":{"source":"Master","law":{"type":"sine","amplitude":2,"frequency":-0.5,"phaseDeg":25}{{{tolerance}}} } }
            ]}
            """);
        var tree = KinematicTree.Parse(definition.RootElement);
        var reports = new Dictionary<string, KinematicHarmonicApproximation>();
        var exported = KinematicDriveExport.Expand(tree, reports);
        Assert.Equal(3, exported.Nodes.Count(node => node.Drive?.RootId == "Master"));
        if (tolerance.Length != 0)
            Assert.InRange(reports["Slide"].MaximumError, 0, 0.000001);
        using var command = JsonDocument.Parse($$$"""{"{{{address}}}":-43}""");
        var expected = KinematicPoses.Solve(tree, command.RootElement).Last().World;
        var actual = KinematicPoses.Solve(exported, command.RootElement).Last().World;
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], actual[i], 10);
    }

    [Fact]
    public void CascadedSlideCertifiesReentryThroughTableKnot()
    {
        using var definition = JsonDocument.Parse("""
            {"name":"Cascaded slides","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Master","kind":"linear","parent":"Base","direction":[1,0,0],
               "address":"X","min":-20,"max":20,"design":3},
              {"id":"Cam","kind":"linear","parent":"Base","direction":[0,1,0],"min":0,"max":4,
               "drive":{"source":"Master","law":{"type":"polynomial","coefficients":[0,0,0.01]},
                        "xmlTolerance":0.1}},
              {"id":"Slide","kind":"linear","parent":"Cam","direction":[0,0,1],"min":-2,"max":2,
               "drive":{"source":"Cam","law":{"type":"table","points":[[0,0],[1,1],[5,0]]},
                        "xmlTolerance":0.15}}
            ]}
            """);
        var tree = KinematicTree.Parse(definition.RootElement);
        var reports = new Dictionary<string, KinematicHarmonicApproximation>();
        var exported = KinematicDriveExport.Expand(tree, reports);
        var collision = KinematicTree.ForCollision(definition.RootElement, out _, out _, out bool approximated);
        Assert.True(approximated);
        Assert.Equal(exported.Nodes.Select(n => n.Id), collision.Nodes.Select(n => n.Id));
        Assert.NotEmpty(reports["Slide"].Harmonics);
        for (int i = -80; i <= 80; i++)
        {
            using var command = JsonDocument.Parse(JsonSerializer.Serialize(new { X = i / 4d }));
            var expected = KinematicPoses.Solve(tree, command.RootElement).Last().World;
            var actual = KinematicPoses.Solve(collision, command.RootElement).Last().World;
            Assert.InRange(Math.Abs(actual[7] - expected[7]), 0, reports["Cam"].MaximumError + 1e-10);
            Assert.InRange(Math.Abs(actual[11] - expected[11]), 0, reports["Slide"].MaximumError + 1e-10);
            foreach (int index in new[] { 0, 1, 2, 4, 5, 6, 8, 9, 10 })
                Assert.Equal(expected[index], actual[index], 10);
        }
    }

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
