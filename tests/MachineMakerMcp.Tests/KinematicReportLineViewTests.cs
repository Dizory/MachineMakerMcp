using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicReportLineViewTests
{
    [Fact]
    public async Task ProjectsOccludedBoxAndCutsSectionThroughFrontBox()
    {
        var input = StepImageDirectory.Create(facets: true);
        string? published = null;
        try
        {
            object Box(string filename, double[] center, double[] size)
            {
                var mesh = new KinematicSolidMesh();
                mesh.Box(center, size);
                byte[] osd = mesh.Encode([0.3, 0.4, 0.5], default);
                string sha256 = OsdTools.Hash(osd);
                input.Write(filename, osd, sha256);
                return new { path = Path.Combine(input.Path, filename), sha256 };
            }

            var definition = JsonSerializer.SerializeToElement(new
            {
                name = "Two boxes",
                nodes = new object[]
                {
                    new { id = "Base", kind = "base", image = Box("front.osd", [0, 0, 2], [8, 8, 2]) },
                    new { id = "Rear", kind = "fixed", parent = "Base",
                        image = Box("rear.osd", [1, 1, -3], [2, 2, 2]) }
                }
            });
            using var drawing = JsonDocument.Parse("""
                {"scale":{"paper":1,"model":1},"views":[
                    {"name":"Top","hiddenLines":true},{"name":"Side","sectionMm":3}]}
                """);
            using var response = JsonDocument.Parse(await OsdTools.CreateKinematicReport(
                definition, drawing: drawing.RootElement));
            string htmlPath = response.RootElement.GetProperty("path").GetString()!;
            published = Path.GetDirectoryName(htmlPath);
            var sheets = response.RootElement.GetProperty("drawingSheets");
            var top = XDocument.Load(sheets[0].GetProperty("path").GetString()!);
            var section = XDocument.Load(sheets[1].GetProperty("path").GetString()!);
            var html = XDocument.Load(htmlPath);
            XNamespace ns = "http://www.w3.org/2000/svg";
            XElement PathWithRole(XDocument doc, string role) =>
                doc.Descendants(ns + "path").Single(el => (string?)el.Attribute("data-line") == role);

            var hidden = PathWithRole(top, "hidden");
            Assert.Equal("5 3", (string?)hidden.Attribute("stroke-dasharray"));
            string Data(XElement path) => (string)path.Attribute("d")!;
            Assert.Equal(4, Data(PathWithRole(top, "visible")).Count(c => c == 'M'));
            Assert.Equal(12, Data(hidden).Count(c => c == 'M'));
            // The plane cuts the four rectangular faces of the larger box, split into eight triangles.
            Assert.Equal(8, Data(PathWithRole(section, "section")).Count(c => c == 'M'));
            Assert.NotEmpty(Data(PathWithRole(html, "hidden")));
            Assert.NotEmpty(Data(PathWithRole(html, "section")));
        }
        finally
        {
            if (published != null) Directory.Delete(published, recursive: true);
            input.Cleanup();
        }
    }
}
