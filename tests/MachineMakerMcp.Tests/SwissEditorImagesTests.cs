using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class SwissEditorImagesTests
{
    [Theory]
    [InlineData("B1")]
    [InlineData("B2")]
    public async Task MapsSelectedTiltAndFixedHalfIntoNativePageCoordinates(string selected)
    {
        var folder = StepImageDirectory.Create(facets: true);
        try
        {
            var original = JsonSerializer.SerializeToElement(KinematicSplitSwiss.Generate(
                JsonSerializer.Deserialize<JsonElement>("""
                {"name":"Split","axes":{"X1":{"home":4},"Y1":{"home":-6},
                    "B1":{"home":15,"design":5},"B2":{"home":-12,"design":-2}}}
                """))).GetProperty("definition");
            var source = KinematicTree.Parse(original);
            var forB1 = Box("direct.osd", [0, 0, 5], [2, 3, 10], "local");
            var forB2 = Box("reverse.osd", [20, 24, 25], [22, 27, 30], "machineHome");
            var forX1 = Box("slide.osd", [-8, -8, -9], [-4, -3, -6], "local");
            var images = new Dictionary<string, KinematicImage>
            {
                ["AxisB1"] = forB1, ["AxisB2"] = forB2, ["AxisX1"] = forX1
            };
            source = source with { Nodes = source.Nodes.Select(n => n with { Image = images.GetValueOrDefault(n.Id) }).ToArray() };
            var selectedAxis = source.Nodes.Single(n => n.Address == selected);
            var sourcePoses = KinematicPoses.Solve(source, null).ToDictionary(p => p.Node.Id);
            var selectedParent = sourcePoses[selectedAxis.Parent!].Node;
            var pageDefinition = JsonSerializer.SerializeToElement(new
            {
                name = "Native",
                swiss = new
                {
                    maxD = 30, maxZ = 100, thickness = 10, bCenter = selectedParent.Origin,
                    axes = new
                    {
                        X1 = new { min = -100, max = 100, home = 4 },
                        Y1 = new { min = -100, max = 100, home = -6 },
                        X2 = new { min = -100, max = 100 },
                        Z1 = new { min = -100, max = 100 },
                        Z2 = new { min = -100, max = 100 },
                        C1 = new { min = -180, max = 180 },
                        C2 = new { min = -180, max = 180 },
                        B = new { min = -90, max = 90, home = selectedAxis.Home, design = selectedAxis.Design }
                    },
                    tools = new[] { new { group = "AxialTools", slot = 1, number = 11, origin = new[] { 0, 0, 20 } } }
                },
                toolChange = new { positions = new { X1 = 0 } }
            });
            var page = KinematicTree.ForPreview(pageDefinition);
            var pagePoses = KinematicPoses.Solve(page, null).ToDictionary(p => p.Node.Id);
            var bindings = await SwissEditorImages.Bind(source, page, selected, folder, CancellationToken.None);
            Assert.Equal(2, bindings.Count);

            string inactive = selected == "B1" ? "AxisB2" : "AxisB1";
            foreach (var (owner, owners) in new Dictionary<string, string[]>
            {
                ["AxisB"] = [selectedAxis.Id], ["AxisX1"] = ["AxisX1", inactive]
            })
            {
                var bytes = await File.ReadAllBytesAsync(bindings[owner]!["path"]!.GetValue<string>());
                Assert.Equal(bindings[owner]!["sha256"]!.GetValue<string>(), OsdTools.Hash(bytes));
                var mesh = OsdMesh.Decode(bytes, placed: true, CancellationToken.None);
                var actual = mesh.Vertices.Select(v => Point(pagePoses[owner].World, v)).ToArray();
                var expected = new List<double[]>();
                foreach (string id in owners)
                {
                    var image = images[id];
                    var input = await File.ReadAllBytesAsync(image.Path);
                    var vertices = OsdMesh.Decode(input, placed: true, CancellationToken.None).Vertices;
                    expected.AddRange(image.Frame == "machineHome" ? vertices :
                        vertices.Select(v => Point(sourcePoses[id].World, v)));
                }
                Assert.Equal(expected.Count, actual.Length);
                for (int i = 0; i < actual.Length; i++)
                for (int j = 0; j < 3; j++)
                    Assert.InRange(Math.Abs(expected[i][j] - actual[i][j]), 0, 1e-5);
            }

            var emptySource = source with { Nodes = source.Nodes.Select(n => n with { Image = null }).ToArray() };
            string other = selected == "B1" ? "B2" : "B1";
            var empty = await SwissEditorImages.Bind(emptySource, page, other, folder, CancellationToken.None);
            Assert.Single(empty);
            Assert.True(empty["AxisX1"]!["allowEmptyAxis"]!.GetValue<bool>());
            var emptyBytes = await File.ReadAllBytesAsync(empty["AxisX1"]!["path"]!.GetValue<string>());
            Assert.True(OsdExchange.Read(emptyBytes, CancellationToken.None, out _).metadataOnly);
        }
        finally { folder.Cleanup(); }

        KinematicImage Box(string name, double[] min, double[] max, string frame)
        {
            var mesh = new KinematicSolidMesh();
            mesh.Box(min, max);
            var bytes = mesh.Encode([0.3, 0.6, 0.9], CancellationToken.None);
            string hash = OsdTools.Hash(bytes);
            folder.Write(name, bytes, hash);
            return new KinematicImage(Path.Combine(folder.Path, name), hash, false, frame);
        }

        static double[] Point(double[] matrix, double[] v) => Enumerable.Range(0, 3).Select(i =>
            matrix[4 * i] * v[0] + matrix[4 * i + 1] * v[1] + matrix[4 * i + 2] * v[2] + matrix[4 * i + 3]).ToArray();
    }
}
