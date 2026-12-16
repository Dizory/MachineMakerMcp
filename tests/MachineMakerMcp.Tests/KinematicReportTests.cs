using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicReportTests
{
    [Fact]
    public async Task ReportsPlacedGeometryAndSeparatesDeclaredDimensionsFromMeasuredExtents()
    {
        var inputFiles = StepImageDirectory.Create(facets: true);
        string? reportPath = null;
        try
        {
            var mesh = new KinematicSolidMesh();
            mesh.Box([110, 0, 0], [20, 10, 4]);
            byte[] data = mesh.Encode([0.5, 0.5, 0.5], CancellationToken.None);
            string hash = OsdTools.Hash(data);
            inputFiles.Write("sample.osd", data, hash);
            string osdPath = Path.Combine(inputFiles.Path, "sample.osd");
            const string machineName = "Fixture <script>alert('x')</script> & cell";
            var definition = JsonSerializer.SerializeToElement(new
            {
                name = machineName,
                nodes = new object[]
                {
                    new { id = "Base", kind = "base" },
                    new { id = "Carriage", kind = "linear", parent = "Base", address = "X1", channel = 2,
                        origin = new[] { 100, 0, 0 }, direction = new[] { 1, 0, 0 }, min = 0, max = 80, home = 10,
                        image = new { path = osdPath, sha256 = hash, frame = "machineHome" } }
                },
                drawingDimensions = new[] { new { view = "Front", orientation = "Horizontal", offset = 12,
                    first = new[] { 0, 0, 0 }, second = new { node = "Carriage", local = new[] { 0, 0, 0 }, world = new[] { 100, 0, 0 } } } }
            });
            using var result = JsonDocument.Parse(await OsdTools.CreateKinematicReport(definition, JsonSerializer.SerializeToElement(new { X1 = 20 })));
            reportPath = result.RootElement.GetProperty("path").GetString()!;
            var html = File.ReadAllText(reportPath);
            var report = XDocument.Parse(html);
            XNamespace tag = "http://www.w3.org/1999/xhtml";
            XNamespace svg = "http://www.w3.org/2000/svg";
            Assert.Equal(machineName, report.Descendants(tag + "h1").Single().Value);
            Assert.DoesNotContain("<script>", html);
            Assert.DoesNotContain(osdPath, html);
            Assert.Empty(report.Descendants().Attributes("href"));
            Assert.Empty(report.Descendants().Attributes("src"));
            Assert.Equal(3, report.Descendants(svg + "svg").Count());
            Assert.Equal(3, report.Descendants(svg + "rect").Count());
            Assert.Contains("120 мм", report.Descendants(svg + "text").Select(element => element.Value));
            Assert.Contains(report.Descendants(tag + "tr"), row => row.Elements(tag + "td").Select(cell => cell.Value)
                .SequenceEqual(new[] { "Carriage", "OSD · габарит", "20", "10", "4" }));
            Assert.Contains(report.Descendants(tag + "tr"), row => row.Elements(tag + "td").Select(cell => cell.Value)
                .SequenceEqual(new[] { "Carriage", "X1", "2", "CNC", "мм", "0", "80", "10", "20" }));

            var front = report.Descendants(svg + "svg").First();
            double left = (double)front.Element(svg + "rect")!.Attribute("x")!;
            double width = (double)front.Element(svg + "rect")!.Attribute("width")!;
            Assert.Equal((double)front.Elements(svg + "circle").Last().Attribute("cx")!, left + width / 2, 2);
        }
        finally
        {
            inputFiles.Cleanup();
            if (reportPath != null)
            {
                File.Delete(reportPath);
                Directory.Delete(Path.GetDirectoryName(reportPath)!);
            }
        }
    }
}
