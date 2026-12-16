using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicReportDrawingTests
{
    [Fact]
    public async Task ExportsEditableMirroredSheetAtRequestedPaperScale()
    {
        using var definition = JsonDocument.Parse("""
            {"name":"Assembly & fixture","nodes":[{"id":"Base","kind":"base"}],
             "drawingDimensions":[{"view":"Front","orientation":"Horizontal","offset":12,
                 "first":[0,0,0],"second":[100,0,0]}]}
            """);
        using var drawing = JsonDocument.Parse("""
            {"paper":"A4","scale":{"paper":1,"model":2},
             "views":[{"name":"Front","reverseHorizontal":true}],
             "documentNumber":"ASSY-001","revision":"B"}
            """);
        using var response = JsonDocument.Parse(await OsdTools.CreateKinematicReport(
            definition.RootElement, drawing: drawing.RootElement));
        var sheet = response.RootElement.GetProperty("drawingSheets").EnumerateArray().Single();
        string svgPath = sheet.GetProperty("path").GetString()!;
        string htmlPath = response.RootElement.GetProperty("path").GetString()!;
        try
        {
            byte[] svgBytes = await File.ReadAllBytesAsync(svgPath);
            Assert.Equal(OsdTools.Hash(svgBytes), sheet.GetProperty("sha256").GetString());
            var svg = XDocument.Load(svgPath).Root!;
            XNamespace ns = "http://www.w3.org/2000/svg";
            Assert.Equal("297mm", svg.Attribute("width")!.Value);
            Assert.Equal("210mm", svg.Attribute("height")!.Value);
            Assert.Equal("0 0 297 210", svg.Attribute("viewBox")!.Value);
            var project = svg.Elements(ns + "g").Single(group => group.Attribute("id")!.Value == "projection");
            var transform = project.Attribute("transform")!.Value;
            double unit = double.Parse(transform.Split("scale(")[1].TrimEnd(')'), CultureInfo.InvariantCulture);
            var dimension = project.Elements(ns + "line").Single(e => (string?)e.Attribute("stroke") == "#205c3a");
            double x1 = (double)dimension.Attribute("x1")!, x2 = (double)dimension.Attribute("x2")!;
            Assert.True(x1 > x2);
            Assert.Equal(50, (x1 - x2) * unit, 3);
            Assert.Equal(2, project.Elements(ns + "polygon").Count());
            Assert.Contains(svg.Descendants(ns + "text"), e => e.Value == "100 мм");
            Assert.Contains(svg.Descendants(ns + "text"), e => e.Value == "Обозначение ASSY-001");
            Assert.Contains(svg.Descendants(ns + "text"), e => e.Value == "A4 · 1:2 · лист 1/1");
        }
        finally
        {
            File.Delete(svgPath);
            File.Delete(htmlPath);
            Directory.Delete(Path.GetDirectoryName(htmlPath)!);
        }
    }

    [Fact]
    public async Task AppliesEditorDimensionStyleToReportAndSheet()
    {
        using var definition = JsonDocument.Parse("""
            {"name":"Assembly","nodes":[{"id":"Base","kind":"base"}],
             "drawingDimensions":[{"view":"Front","first":[0,0,0],"second":[20,0,0],
                 "lineColor":"#123456","textColor":"#abcdef","lineWidth":2.5,"textSize":14}]}
            """);
        using var drawing = JsonDocument.Parse("""
            {"scale":{"paper":1,"model":1},"views":[{"name":"Front"}]}
            """);
        using var response = JsonDocument.Parse(await OsdTools.CreateKinematicReport(
            definition.RootElement, drawing: drawing.RootElement));
        string htmlPath = response.RootElement.GetProperty("path").GetString()!;
        string svgPath = response.RootElement.GetProperty("drawingSheets")[0].GetProperty("path").GetString()!;
        try
        {
            XNamespace ns = "http://www.w3.org/2000/svg";
            var svg = XDocument.Load(svgPath);
            Assert.Equal(3, svg.Descendants(ns + "line").Count(line =>
                (string?)line.Attribute("stroke") == "#123456" && (double?)line.Attribute("stroke-width") == 2.5));
            Assert.Equal(2, svg.Descendants(ns + "polygon").Count(e => (string?)e.Attribute("fill") == "#123456"));
            Assert.Contains(svg.Descendants(ns + "text"), e => e.Value == "20 мм" &&
                (string?)e.Attribute("fill") == "#abcdef" && (double?)e.Attribute("font-size") == 14);
            string html = await File.ReadAllTextAsync(htmlPath);
            Assert.Contains("stroke-width=\"2.5\"", html);
            Assert.Contains("fill=\"#abcdef\"", html);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(htmlPath)!, recursive: true);
        }
    }

    [Fact]
    public async Task DrawingDimensionDefaultsAllowIndividualOverrides()
    {
        using var definition = JsonDocument.Parse("""
            {"name":"Assembly","nodes":[{"id":"Base","kind":"base"}],
             "drawingDimensions":[{"view":"Front","first":[0,0,0],"second":[20,0,0],
                 "lineColor":"#123456"}]}
            """);
        using var editorDefinition = JsonDocument.Parse("""
            {"name":"Assembly","nodes":[{"id":"Base","kind":"base"}],
             "drawingDimensions":[{"view":"Front","first":[0,0,0],"second":[20,0,0],
                 "lineColor":"#dddddd","textColor":"#abcdef","lineWidth":2.5,"textSize":14}]}
            """);
        using var draft = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(editorDefinition.RootElement));
        string path = draft.RootElement.GetProperty("path").GetString()!;
        string sha256 = OsdTools.Hash(await File.ReadAllBytesAsync(path));
        var drawing = JsonSerializer.SerializeToElement(new
        {
            scale = new { paper = 1, model = 1 }, views = new[] { new { name = "Front" } },
            dimensionStyleFromXml = new { path, sha256, dimensionIndex = 0 }
        });
        using var response = JsonDocument.Parse(await OsdTools.CreateKinematicReport(
            definition.RootElement, drawing: drawing));
        string htmlPath = response.RootElement.GetProperty("path").GetString()!;
        string svgPath = response.RootElement.GetProperty("drawingSheets")[0].GetProperty("path").GetString()!;
        try
        {
            foreach (string output in new[] { htmlPath, svgPath })
            {
                string content = await File.ReadAllTextAsync(output);
                Assert.Contains("stroke=\"#123456\"", content);
                Assert.Contains("stroke-width=\"2.5\"", content);
                Assert.Contains("fill=\"#abcdef\"", content);
                Assert.Contains("font-size=\"14\"", content);
                Assert.DoesNotContain("#dddddd", content);
            }
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
            Directory.Delete(Path.GetDirectoryName(htmlPath)!, recursive: true);
        }
    }
}
