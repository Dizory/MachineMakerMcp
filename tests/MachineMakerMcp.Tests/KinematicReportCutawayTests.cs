using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicReportCutawayTests
{
    [Fact]
    public async Task HatchesClosedTubeAroundTheBoreAndLeavesOpenSectionUnfilled()
    {
        var input = StepImageDirectory.Create(facets: true);
        string? published = null;
        try
        {
            object Image(string filename, byte[] osd)
            {
                string sha256 = OsdTools.Hash(osd);
                input.Write(filename, osd, sha256);
                return new { path = Path.Combine(input.Path, filename), sha256 };
            }

            var tube = new KinematicSolidMesh();
            tube.Sleeve(12, -2, 2, bore: 5, segments: 16);
            var partBehind = new KinematicSolidMesh();
            partBehind.Box([0, 0, -6], [3, 3, 2]);
            double[] identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
            byte[] open = OsdMeshWriter.Encode(new OsdMesh([[15, 0, -2], [17, 0, 2], [19, 3, -2]], [[0, 1, 2]]),
                identity, "The CAM", [0.6, 0.6, 0.6], default);
            var definition = JsonSerializer.SerializeToElement(new
            {
                name = "Tube cutaway",
                nodes = new object[]
                {
                    new { id = "Base", kind = "base", image = Image("tube.osd", tube.Encode([0.3, 0.4, 0.5], default)) },
                    new { id = "Rear", kind = "fixed", parent = "Base",
                        image = Image("rear.osd", partBehind.Encode([0.3, 0.4, 0.5], default)) },
                    new { id = "Open", kind = "fixed", parent = "Base", image = Image("open.osd", open) }
                }
            });
            using var drawing = JsonDocument.Parse("""
                {"scale":{"paper":1,"model":1},"views":[{"name":"Top","sectionMm":0,"cutaway":true}]}
                """);
            using var response = JsonDocument.Parse(await OsdTools.CreateKinematicReport(
                definition, drawing: drawing.RootElement));
            string htmlPath = response.RootElement.GetProperty("path").GetString()!;
            published = Path.GetDirectoryName(htmlPath);
            var sheet = response.RootElement.GetProperty("drawingSheets")[0];
            Assert.True(sheet.GetProperty("cutaway").GetBoolean());
            var documents = new[] { XDocument.Load(htmlPath), XDocument.Load(sheet.GetProperty("path").GetString()!) };
            XNamespace ns = "http://www.w3.org/2000/svg";
            foreach (var doc in documents)
            {
                var cutaway = doc.Descendants(ns + "g").Single(e => (string?)e.Attribute("data-quality") == "cutaway");
                XElement PathWithRole(string role) => cutaway.Elements(ns + "path")
                    .Single(e => (string?)e.Attribute("data-line") == role);
                var material = PathWithRole("section-material");
                Assert.Equal("evenodd", (string?)material.Attribute("fill-rule"));
                Assert.Equal("url(#section-hatch-top)", (string?)material.Attribute("fill"));
                Assert.Equal(2, ((string)material.Attribute("d")!).Count(c => c == 'Z'));
                Assert.Equal(65, ((string)PathWithRole("section").Attribute("d")!).Count(c => c == 'M'));
                Assert.NotNull(PathWithRole("visible"));
                Assert.NotNull(PathWithRole("hidden"));
            }
        }
        finally
        {
            if (published != null) Directory.Delete(published, recursive: true);
            input.Cleanup();
        }
    }
}
