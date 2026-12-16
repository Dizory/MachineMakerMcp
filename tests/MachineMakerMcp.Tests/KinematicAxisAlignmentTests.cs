using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp.Tests;

public sealed class KinematicAxisAlignmentTests
{
    [Fact]
    public async Task ChangesRotaryAxisInWorldCoordinatesAndCompensatesItsGeometryAndDescendants()
    {
        var source = StepImageDirectory.Create(facets: true);
        string? outputPath = null;
        try
        {
            var mesh = new KinematicSolidMesh();
            mesh.Box([0, 0, 0], [4, 6, 8]);
            byte[] data = mesh.Encode([0.5, 0.5, 0.5], CancellationToken.None);
            string hash = OsdTools.Hash(data);
            source.Write("joint.osd", data, hash);
            using var input = JsonDocument.Parse("""
                {"name":"Fixture","nodes":[
                    {"id":"Base","kind":"base"},
                    {"id":"Mount","parent":"Base","kind":"fixed","origin":[10,20,30],"rotation":[0,0,90]},
                    {"id":"Pivot","parent":"Mount","kind":"rotary","address":"B","direction":[0,0,1],"min":-90,"max":90},
                    {"id":"Fixture","parent":"Pivot","kind":"fixed","origin":[2,0,3],"rotation":[0,0,30]},
                    {"id":"Stock","parent":"Fixture","kind":"workpiece","number":1,"origin":[3,4,0]}
                ]}
                """);
            var authored = JsonNode.Parse(input.RootElement.GetRawText())!;
            authored["nodes"]![2]!["image"] = JsonSerializer.SerializeToNode(new { path = Path.Combine(source.Path,"joint.osd"), sha256 = hash });
            var original = JsonSerializer.SerializeToElement(authored);
            using var response = JsonDocument.Parse(await OsdTools.AlignKinematicAxis(original, "Pivot", [10, 25, 30], [10, 30, 30]));
            var result = response.RootElement;
            var definition = result.GetProperty("draftArguments").GetProperty("definition");
            var axis = definition.GetProperty("nodes")[2];
            string sha256 = axis.GetProperty("image").GetProperty("sha256").GetString()!;
            outputPath = axis.GetProperty("image").GetProperty("path").GetString()!;
            Assert.Equal(2, result.GetProperty("preservedDescendantCount").GetInt32());
            Assert.Equal("Pivot", result.GetProperty("rewrittenImages")[0].GetString());
            var direction = axis.GetProperty("direction");
            Assert.Equal(1, direction[0].GetDouble(), 9);
            Assert.Equal(0, direction[1].GetDouble(), 9);
            var prior = KinematicPoses.Solve(KinematicTree.ForPreview(original), null).ToDictionary(p => p.Node.Id);
            var aligned = KinematicPoses.Solve(KinematicTree.ForPreview(definition), null).ToDictionary(p => p.Node.Id);
            Assert.Equal(25, aligned["Pivot"].World[7], 9);
            foreach (string id in new[] { "Fixture", "Stock" })
            for (int i = 0; i < 16; i++)
                Assert.Equal(prior[id].World[i], aligned[id].World[i], 9);
            var newSource = await File.ReadAllBytesAsync(outputPath);
            Assert.Equal(sha256, OsdTools.Hash(newSource));
            var oldImage = OsdExchange.Read(data, default, out _).matrixRowMajor;
            var newImage = OsdExchange.Read(newSource, default, out _).matrixRowMajor;
            var oldWorld = KinematicPoses.Multiply(prior["Pivot"].World, oldImage);
            var newWorld = KinematicPoses.Multiply(aligned["Pivot"].World, newImage);
            for (int i = 0; i < 16; i++)
                Assert.Equal(oldWorld[i], newWorld[i], 9);
        }
        finally
        {
            source.Cleanup();
            if (outputPath != null)
            {
                File.Delete(outputPath);
                Directory.Delete(Path.GetDirectoryName(outputPath)!);
            }
        }
    }
}
