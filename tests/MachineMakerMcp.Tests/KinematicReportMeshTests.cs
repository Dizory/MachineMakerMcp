using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicReportMeshTests
{
    [Fact]
    public async Task ProjectsBoreAndRetainsDimensionsWithAnOverBudgetPart()
    {
        var inputs = StepImageDirectory.Create(facets: true);
        string? reportPath = null;
        try
        {
            object Sleeve(string id, int segments)
            {
                var geometry = new KinematicSolidMesh();
                geometry.Sleeve(12, -1, 1, bore: 5, segments: segments);
                byte[] data = geometry.Encode([0.3, 0.4, 0.5], CancellationToken.None);
                string hash = OsdTools.Hash(data), file = id + ".osd";
                inputs.Write(file, data, hash);
                return new { path = Path.Combine(inputs.Path, file), sha256 = hash };
            }
            var definition = JsonSerializer.SerializeToElement(new
            {
                name = "Projected bore", nodes = new object[]
                {
                    new { id = "Base", kind = "base" },
                    new { id = "Sleeve", parent = "Base", kind = "linear", address = "X1", min = 0, max = 80,
                        direction = new[] { 1, 0, 0 }, image = Sleeve("Sleeve", 24) },
                    new { id = "Heavy", parent = "Base", kind = "fixed", origin = new[] { -30, 0, 0 }, image = Sleeve("Heavy", 800) }
                },
                drawingDimensions = new[] { new { view = "Top", orientation = "Horizontal", offset = 14,
                    first = new[] { 0, 0, 0 }, second = new { node = "Sleeve", local = new[] { 0, 0, 0 },
                        world = new[] { 0, 0, 0 } } } }
            });
            var result = JsonSerializer.Deserialize<JsonElement>(await OsdTools.CreateKinematicReport(definition,
                JsonSerializer.SerializeToElement(new { X1 = 30 }), "mesh"));
            reportPath = result.GetProperty("path").GetString()!;
            Assert.Equal("mesh", result.GetProperty("projectionMode").GetString());
            Assert.Empty(result.GetProperty("unavailableGeometry").EnumerateArray());
            var projections = result.GetProperty("projections").EnumerateArray().ToArray();
            Assert.Equal(192, projections[0].GetProperty("triangleCount").GetInt32());
            Assert.Equal("meshVertexBudget", projections[1].GetProperty("fallbackReason").GetString());

            var report = XDocument.Load(reportPath);
            XNamespace html = "http://www.w3.org/1999/xhtml";
            Assert.Contains(report.Descendants(html + "p"), p => p.Value.Contains("Heavy (превышен бюджет вершин сетки)"));
            XNamespace svg = "http://www.w3.org/2000/svg";
            XElement plan = report.Descendants(svg + "svg").Last();
            var silhouette = plan.Elements(svg + "g").Single(item => (string?)item.Attribute("data-node") == "Sleeve");
            var facePath = silhouette.Elements(svg + "path").Single(item => (string?)item.Attribute("fill-rule") == "nonzero");
            var fallback = plan.Elements(svg + "rect").Single();
            Assert.Equal("Heavy", (string?)fallback.Attribute("data-node"));
            Assert.NotNull(fallback.Attribute("stroke-dasharray"));
            Assert.Contains("30 мм", plan.Elements(svg + "text").Select(e => e.Value));

            var origin = plan.Elements(svg + "circle").Single(e => e.Element(svg + "title")!.Value == "Sleeve");
            double x = (double)origin.Attribute("cx")!, y = (double)origin.Attribute("cy")!;
            var triangles = Regex.Matches((string)facePath.Attribute("d")!, @"M([^L]+)L([^Z]+)Z")
                .Select(match => (match.Groups[1].Value + " " + match.Groups[2].Value).Split(' ')
                    .Select(n => double.Parse(n, CultureInfo.InvariantCulture)).ToArray()).ToArray();
            Assert.NotEmpty(triangles);
            Assert.DoesNotContain(triangles, triangle => Contains(triangle, x, y));
            var vertex = triangles.SelectMany(triangle => new[] { triangle[0], triangle[2], triangle[4] }).Max();
            Assert.Contains(triangles, triangle => Contains(triangle, x + (vertex - x) * 0.7, y));
        }
        finally
        {
            inputs.Cleanup();
            if (reportPath != null)
            {
                File.Delete(reportPath);
                Directory.Delete(Path.GetDirectoryName(reportPath)!);
            }
        }
    }

    private static bool Contains(double[] triangle, double x, double y) =>
        Side(triangle, x, y, 0, 2) >= -1e-8 && Side(triangle, x, y, 2, 4) >= -1e-8 &&
        Side(triangle, x, y, 4, 0) >= -1e-8;

    private static double Side(double[] triangle, double x, double y, int a, int b) =>
        (triangle[b] - triangle[a]) * (y - triangle[a + 1]) - (triangle[b + 1] - triangle[a + 1]) * (x - triangle[a]);
}
