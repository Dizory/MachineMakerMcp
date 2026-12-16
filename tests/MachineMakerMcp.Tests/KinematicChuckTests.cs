using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicChuckTests
{
    [Fact]
    public async Task OneOpeningCommandMovesAllJawsRadiallyWithTheMountedSpindle()
    {
        using var source = JsonDocument.Parse("""
            {"name":"Synthetic spindle","group":"Turning","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Spindle","kind":"rotary","parent":"Base","address":"C2","direction":[0,0,1],
               "unlimited":true,"channel":2,"origin":[100,200,300]},
              {"id":"Mount","kind":"fixed","parent":"Spindle","origin":[10,0,0]}
            ]}
            """);
        using var dimensions = JsonDocument.Parse("""
            {"bodyDiameter":160,"bodyLength":45,"boreDiameter":40,"jawCount":3,
             "jawInnerRadius":25,"jawLength":28,"jawWidth":18,"jawHeight":8,"jawTravel":12,"phaseAngle":15}
            """);
        using var generated = JsonDocument.Parse(await OsdTools.GenerateLatheChuck(dimensions.RootElement,
            id: "SubChuck", address: "J2", definition: source.RootElement, parent: "Mount",
            origin: [3, 0, 5], rotation: [0, 0, 30]));
        var result = generated.RootElement;
        string folder = result.GetProperty("folder").GetString()!;
        try
        {
            var definition = result.GetProperty("draftArguments").GetProperty("definition");
            var tree = KinematicTree.ForPreview(definition);
            Assert.Equal(7, tree.Nodes.Length);
            Assert.Equal("Turning", tree.Group);
            var body = tree.Nodes.Single(node => node.Id == "SubChuck");
            Assert.Equal("Mount", body.Parent);
            Assert.Equal("fixed", body.Kind);
            var jaws = tree.Nodes.Where(node => node.Parent == body.Id).ToArray();
            Assert.Equal(new[] { "SubChuckJaw1", "SubChuckJaw2", "SubChuckJaw3" }, jaws.Select(node => node.Id));
            Assert.Equal("J2", Assert.Single(jaws, node => node.Address != null).Address);
            Assert.All(jaws, jaw => Assert.Equal(2, jaw.Channel));
            Assert.All(jaws.Skip(1), jaw => Assert.Equal("SubChuckJaw1", jaw.Drive!.RootId));

            foreach (double opening in new[] { 0d, 4d, 12d })
            {
                var positions = JsonSerializer.SerializeToElement(new { C2 = 90, J2 = opening });
                var poses = KinematicPoses.Solve(tree, positions).ToDictionary(pose => pose.Node.Id);
                var bodyWorld = poses[body.Id].World;
                Assert.Equal(100, bodyWorld[3], 8);
                Assert.Equal(213, bodyWorld[7], 8);
                Assert.Equal(305, bodyWorld[11], 8);

                for (int i = 0; i < jaws.Length; i++)
                {
                    var pose = poses[jaws[i].Id];
                    double angle = (90 + 30 + 15 + i * 120) * (Math.PI / 180);
                    Assert.Equal(opening, pose.Position!.Value, 8);
                    double radius = 25 + 28d / 2 + opening;
                    Assert.Equal(100 + radius * Math.Cos(angle), pose.World[3], 8);
                    Assert.Equal(213 + radius * Math.Sin(angle), pose.World[7], 8);
                    Assert.Equal(309, pose.World[11], 8);
                }
            }
            var outsideTravel = JsonSerializer.SerializeToElement(new { J2 = 13 });
            Assert.Throws<McpException>(() => KinematicPoses.Solve(tree, outsideTravel).ToArray());

            var xml = KinematicXml.Build(tree, definition, "ChuckExample", Guid.Empty);
            var jawParameters = xml.Descendants("ParameterName").Where(element =>
                ((string?)element.Parent!.Attribute("ID"))?.StartsWith("SubChuckJaw", StringComparison.Ordinal) == true)
                .ToArray();
            Assert.Equal(3, jawParameters.Length);
            Assert.All(jawParameters,
                element => Assert.Equal("SubChuckJaw1Pos", (string?)element.Attribute("DefaultValue")));
            Assert.Equal(2, xml.Descendants("MachineStateParameters").Single().Elements().Count());

            foreach (var node in jaws.Prepend(body))
            {
                var image = Assert.IsType<KinematicImage>(node.Image);
                Assert.Equal("local", image.Frame);
                byte[] bytes = File.ReadAllBytes(image.Path);
                Assert.Equal(image.Sha256, OsdTools.Hash(bytes));
                var mesh = OsdMesh.Decode(bytes, false, CancellationToken.None);
                if (node == body)
                {
                    Assert.Equal(-45, mesh.Vertices.Min(p => p[2]), 6);
                    Assert.Equal(0, mesh.Vertices.Max(p => p[2]), 6);
                    Assert.Equal(20, mesh.Vertices.Min(p => double.Hypot(p[0], p[1])), 5);
                }
                else
                {
                    Assert.Equal(12, mesh.Triangles.Length);
                    Assert.Equal(-4, mesh.Vertices.Min(p => p[2]), 6);
                    Assert.Equal(4, mesh.Vertices.Max(p => p[2]), 6);
                }
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
