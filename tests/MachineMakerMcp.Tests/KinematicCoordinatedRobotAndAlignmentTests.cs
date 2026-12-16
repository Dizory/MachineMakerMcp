using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp.Tests;

public sealed class KinematicCoordinatedRobotAndAlignmentTests
{
    [Fact]
    public void RobotPathCoordinatesSlidesOnBothBranchesAndExportsTheSameTree()
    {
        using var setup = JsonDocument.Parse("""
            {
                "rail":{"point":[3,0,0],"direction":[1,0,0],"min":-100,"max":100},
                "base":{"origin":[2,0,0]},
                "joints":[{"point":[0,0,0],"direction":[0,0,1],"kind":"linear","min":-100,"max":100}],
                "flange":{"point":[0,0,0]},
                "positioner":{
                    "axes":[{"point":[5,2,0],"direction":[0,1,0],"kind":"linear","min":-100,"max":100}],
                    "workpiece":{"point":[5,2,0]}
                }
            }
            """);
        using var layout = JsonDocument.Parse(OsdTools.GenerateRobotLayout("Robot and positioner", setup.RootElement));
        var definition = layout.RootElement.GetProperty("draftArguments").GetProperty("definition");
        using var solved = JsonDocument.Parse(OsdTools.SolveRobotLayoutPath(definition,
            [new([10, 4, 7], [0, 0, 0]), new([15, 7, 9], [0, 0, 0])]));
        var result = solved.RootElement;
        Assert.Equal("sampled_within_tolerances", result.GetProperty("status").GetString());
        var samples = result.GetProperty("samples");
        var last = samples[samples.GetArrayLength() - 1].GetProperty("pose").GetProperty("positions");
        Assert.Equal(15, last.GetProperty("E1").GetDouble(), 3);
        Assert.Equal(-9, last.GetProperty("E2").GetDouble(), 3);
        Assert.Equal(9, last.GetProperty("A1").GetDouble(), 3);
        using var unreachable = JsonDocument.Parse(OsdTools.SolveRobotLayoutPath(definition,
            [new([1000, 0, 0])]));
        Assert.Equal("stopped", unreachable.RootElement.GetProperty("status").GetString());

        var tree = KinematicTree.ForPreview(definition);
        var xml = KinematicXml.Build(tree, definition, "RobotCell", Guid.NewGuid());
        var nodes = xml.Descendants("SCType").ToLookup(element => (string?)element.Attribute("ID"));
        Assert.Same(nodes["Rail"].Single(), nodes["RobotBase"].Single().Parent);
        Assert.Same(nodes["External1"].Single(), nodes["WorkpieceWorkpieceWrapper"].Single().Parent);
        Assert.Same(nodes["Flange"].Single(), nodes["TCP"].Single().Parent);
        Assert.NotEmpty(nodes["CoordinatedRobot"]);
    }

    [Fact]
    public async Task AlignmentPreservesDrivenFramesAndParametricOriginsAcrossDimensionChanges()
    {
        using var input = JsonDocument.Parse("""
            {
                "name":"Parametric followers",
                "machineDimensions":{"Reach":12,"Height":7},
                "nodes":[
                    {"id":"Base","kind":"base"},
                    {"id":"Pivot","kind":"rotary","parent":"Base","direction":[0,0,1],
                     "address":"B","design":15,"min":-45,"max":45,"origin":["[MachineDimensions.Reach]+5",0,0]},
                    {"id":"Follower","kind":"rotary","parent":"Pivot","direction":[0,0,1],
                     "min":-90,"max":100,"drive":{"source":"Pivot","ratio":-2,"offset":5},
                     "origin":[0,"-[MachineDimensions.Height]",0]},
                    {"id":"Probe","kind":"fixed","parent":"Follower","origin":[3,4,0]}
                ],
                "drawingDimensions":[{"view":"Front","first":{"node":"Pivot","local":[0,0,3],"world":[17,0,3]},
                    "second":[20,0,3]}]
            }
            """);
        using var alignment = JsonDocument.Parse(await OsdTools.AlignKinematicAxis(input.RootElement, "Pivot",
            [20, 2, 0], [20, 3, 0]));
        var result = alignment.RootElement;
        Assert.Equal("Follower", result.GetProperty("preservedDrivenAxes")[0].GetString());
        var definition = result.GetProperty("draftArguments").GetProperty("definition");
        Assert.Equal(2, result.GetProperty("compensatedOrigins").GetArrayLength());
        var anchor = definition.GetProperty("drawingDimensions")[0].GetProperty("first").GetProperty("local");
        var aligned = KinematicTree.ForPreview(definition).Nodes.Single(node => node.Id == "Pivot");
        var basis = KinematicXml.Basis(aligned);
        for (int i = 0; i < 3; i++)
        {
            double world = aligned.Origin[i] + Enumerable.Range(0, 3).Sum(j => basis[4 * i + j] * anchor[j].GetDouble());
            Assert.Equal(new double[] { 17, 0, 3 }[i], world, 9);
        }

        var before = AtChangedDimensions(input.RootElement);
        var after = AtChangedDimensions(definition);
        foreach (string id in new[] { "Follower", "Probe" })
            Assert.Equal(before[id], after[id]);

        var xml = KinematicXml.Build(KinematicTree.ForPreview(definition), definition, "Aligned", Guid.NewGuid());
        var translateY = xml.Descendants("SCType")
            .Where(item => (string?)item.Attribute("Type") == "TTranslateY")
            .Select(item => (string?)item.Attribute("DefaultValue"));
        Assert.Contains("-[MachineDimensions.Height]", translateY);
        Assert.Contains("-2", translateY);

        static Dictionary<string, double[]> AtChangedDimensions(JsonElement input)
        {
            var edit = JsonNode.Parse(input.GetRawText())!;
            edit["machineDimensions"]!["Reach"] = 20;
            edit["machineDimensions"]!["Height"] = 11;
            var compiled = KinematicTree.ForPreview(JsonSerializer.SerializeToElement(edit));
            var design = JsonSerializer.SerializeToElement(new { B = 15 });
            return KinematicPoses.Solve(compiled, design).ToDictionary(pose => pose.Node.Id, pose => pose.World);
        }
    }
}
