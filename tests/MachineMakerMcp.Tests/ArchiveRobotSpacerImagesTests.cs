using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveRobotSpacerImagesTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExportsSpacerGeometryInMountFrameAndRestoresOriginalImages(bool mechanism)
    {
        var folder = StepImageDirectory.CreateKinematicDraft();
        var outputs = new HashSet<string>();
        try
        {
            double[] pose = ArchiveGraph.Identity();
            pose[11] = 2;
            byte[] image = OsdMeshWriter.Encode(
                new OsdMesh([[0, 0, 0], [1, 0, 0], [0, 1, 0]], [[0, 1, 2]]),
                pose, "SprutCAM", [1, 1, 1], default);
            string hash = OsdTools.Hash(image);
            folder.Write("triangle.osd", image, hash);
            var nodes = new JsonArray
            {
                new JsonObject { ["id"] = "Base", ["kind"] = "base" },
                new JsonObject
                {
                    ["id"] = "Riser", ["kind"] = "fixed", ["parent"] = "Base",
                    ["origin"] = new JsonArray(4, 0, 12)
                }
            };
            foreach (var node in nodes)
                node!["image"] = JsonSerializer.SerializeToNode(new { path = Path.Combine(folder.Path, "triangle.osd"), sha256 = hash });
            for (int i = 1; i <= 6; i++)
                nodes.Add(JsonSerializer.SerializeToNode(new
                {
                    id = $"J{i}", kind = "rotary", parent = i == 1 ? "Riser" : $"J{i - 1}", address = $"A{i}",
                    direction = new[] { 0, 0, 1 }, min = -90, max = 90, channel = 1
                }));

            var definition = JsonSerializer.SerializeToElement(new { name = "Spacer", group = "Robot", nodes });
            using var created = JsonDocument.Parse(mechanism
                ? await OsdTools.CreateMmmMechanism(definition, default)
                : await OsdTools.CreateMmaProject(default, definition));
            var archivePath = RememberPath(created);
            var digest = created.RootElement.GetProperty("sha256").GetString()!;
            using (var zip = ZipFile.OpenRead(archivePath))
            {
                using var graphStream = zip.GetEntry("mechanismDescription_v2.xml")!.Open();
                var graph = XElement.Load(graphStream);
                var nativeParts = graph.Descendants().Single(e => e.Name.LocalName == "Nodes").Elements();
                Assert.Equal(7, nativeParts.Count());
                var modelPath = Assert.Single(graph.Descendants(), e => e.Name.LocalName == "FileName" &&
                    e.Value.EndsWith(".osd", StringComparison.Ordinal)).Value;
                using var modelStream = zip.GetEntry(modelPath)!.Open();
                using var model = new MemoryStream();
                await modelStream.CopyToAsync(model);
                var summary = OsdExchange.Read(model.ToArray(), default, out _);
                Assert.Equal(6, summary.surfaceVertices);
                Assert.Equal(new double[] { 0, 0, 2 }, summary.min);
                Assert.Equal(new double[] { 5, 1, 14 }, summary.max);
            }

            await CheckSource(archivePath, digest);
            if (mechanism)
            {
                var library = JsonSerializer.SerializeToElement(new[] { new { path = archivePath, sha256 = digest } });
                using var assembled = JsonDocument.Parse(await OsdTools.CreateMmaProject(default,
                    mechanisms: library, name: "Spacer assembly"));
                string assembledPath = RememberPath(assembled);
                string assembledHash = assembled.RootElement.GetProperty("sha256").GetString()!;
                await CheckSource(assembledPath, assembledHash);
                using var exported = JsonDocument.Parse(await OsdTools.ExportMmmMechanism(assembledPath, assembledHash, 0, default));
                await CheckSource(RememberPath(exported), exported.RootElement.GetProperty("sha256").GetString()!);
            }

            async Task CheckSource(string path, string sha256)
            {
                using var restored = JsonDocument.Parse(await OsdTools.ReopenArchiveDefinition(path, sha256, default));
                var restoredNodes = restored.RootElement.GetProperty("definition").GetProperty("nodes");
                string restoredPath = restoredNodes[0].GetProperty("image").GetProperty("path").GetString()!;
                outputs.Add(Path.GetDirectoryName(restoredPath)!);
                Assert.Equal(image, await File.ReadAllBytesAsync(restoredPath));
                Assert.Equal(restoredPath, restoredNodes[1].GetProperty("image").GetProperty("path").GetString());
            }
        }
        finally
        {
            folder.Cleanup();
            foreach (var path in outputs)
                Directory.Delete(path, recursive: true);
        }

        string RememberPath(JsonDocument report)
        {
            string path = report.RootElement.GetProperty("path").GetString()!;
            outputs.Add(Path.GetDirectoryName(path)!);
            return path;
        }
    }
}
