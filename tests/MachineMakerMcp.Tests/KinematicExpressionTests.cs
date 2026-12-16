using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicExpressionTests
{
    [Fact]
    public void LinkAngleUsesRadiansAndRejectsTravelThroughSingularities()
    {
        var law = new KinematicExpression("180/pi * (asin(x/100) + atan(tan(x/200)) - acos(x/100))", "arm");
        Assert.Equal(-30 + 45 / Math.PI, law.Evaluate(50), 9);
        Assert.Equal((2 / Math.Sqrt(7500) + 1d / 200) * 180 / Math.PI, law.Derivative(50), 9);
        var range = law.Bounds(-50, 50);
        Assert.InRange(law.Evaluate(50), range.Min, range.Max);
        Assert.Throws<McpException>(() => law.Bounds(0, 100));
        Assert.Throws<McpException>(() => new KinematicExpression("tan(x)", "arm").Bounds(1, 2));
    }

    [Fact]
    public void RationalDriveCertifiesExportAndFindsContactBetweenCommands()
    {
        const string formula = "1.5 - x^2 / (1 + x^2)";
        const string definition = """
            {"name":"Nonlinear slide","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Input","kind":"linear","parent":"Base","direction":[0,1,0],"address":"X",
               "min":-1,"max":1,"design":-1,"home":-1},
              {"id":"Slide","kind":"linear","parent":"Base","direction":[1,0,0],"min":0.9,"max":1.6,
               "drive":{"source":"Input","xmlTolerance":0.05,
                        "law":{"type":"expression","expression":"1.5 - x^2 / (1 + x^2)"}}},
              {"id":"Stop","kind":"fixed","parent":"Base","origin":[0.5,0,0]}
            ]}
            """;
        using var input = JsonDocument.Parse(definition);
        var tree = KinematicTree.ForPreview(input.RootElement);
        var slide = tree.Nodes.Single(node => node.Id == "Slide");
        var stop = tree.Nodes.Single(node => node.Id == "Stop");
        Assert.Equal(1.5, slide.Drive!.Position(0));
        Assert.Equal(1, slide.Drive.Position(-1));
        Assert.Equal(1, slide.Drive.Position(1));

        var approximations = new Dictionary<string, KinematicHarmonicApproximation>();
        var expanded = KinematicDriveExport.Expand(tree, approximations);
        Assert.InRange(approximations["Slide"].MaximumError, 0, 0.05);
        Assert.Equal("fixed", expanded.Nodes.Single(node => node.Id == "Slide").Kind);

        var hull = new HullContact.Hull([[0,0,0],[0.1,0,0],[0,0.1,0],[0,0,0.1]],
            [[0,2,1],[0,1,3],[0,3,2],[1,2,3]]);
        double[] identity = [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1];
        var endpoints = new List<SwissTools.ContactPose>();
        long work = 1_000_000;
        foreach (int x in new[] { -1, 1 })
        {
            var poses = KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(new { X = x }))
                .ToDictionary(p => p.Node.Id);
            var endpoint = SwissTools.MeasureContactFrame([hull], [hull],
                new(poses["Slide"].World, poses["Stop"].World), 0.001, default, ref work);
            Assert.Equal("separated", endpoint.Status);
            endpoints.Add(endpoint);
        }
        var report = KinematicSweep.Check(tree, slide, stop, identity, identity, [hull], [hull],
            [new() { ["Input"] = -1 }, new() { ["Input"] = 1 }], endpoints, 0.001, 33, work, default);
        var segment = Assert.Single(report.Segments);
        Assert.Equal("boundedNonlinear", segment.Method);
        Assert.Equal("overlap", segment.Status);
        Assert.Equal(0.5, segment.WitnessFraction);

        using var overtravel = JsonDocument.Parse(definition.Replace("\"max\":1.6", "\"max\":1.4"));
        Assert.Contains("cannot certify", Assert.Throws<McpException>(() => KinematicTree.ForPreview(overtravel.RootElement)).Message);
        using var singular = JsonDocument.Parse(definition.Replace(formula, "1 + 0 / (x - 0.125)"));
        Assert.Contains("denominator", Assert.Throws<McpException>(() => KinematicTree.ForPreview(singular.RootElement)).Message);
    }
}
