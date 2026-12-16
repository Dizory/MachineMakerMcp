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
}
