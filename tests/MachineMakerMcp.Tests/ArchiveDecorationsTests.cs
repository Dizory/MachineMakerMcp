using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveDecorationsTests
{
    [Fact]
    public async Task WritesDimensionAndModelColorsIntoNativeAssembly()
    {
        var definition = JsonSerializer.Deserialize<JsonElement>("""
            {"name":"Decoration fixture",
             "nodes":[{"id":"Base","kind":"base"},
                      {"id":"Tilt","kind":"rotary","parent":"Base","address":"A","direction":[1,0,0],"min":-90,"max":90}],
             "drawingDimensions":[{"view":"Front","orientation":"Vertical","offset":12,"lineWidth":1.5,"textSize":4,
                "lineColor":"#123456","textColor":"#ABCDEF",
                "first":{"node":"Tilt","local":[1,2,3],"world":[4,5,6]},"second":[7,8,9]}],
             "visual":{"nodes":[{"id":"Schema","color":"model"},{"id":"Tilt","color":[0.25,0.5,0.75]}]}}
            """);
        using var output = JsonDocument.Parse(await OsdTools.CreateMmaProject(default, definition));
        string path = output.RootElement.GetProperty("path").GetString()!;
        try
        {
            var schemeOnly = output.RootElement.GetProperty("schemeOnly").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.DoesNotContain("drawingDimensions", schemeOnly);
            Assert.DoesNotContain("visual", schemeOnly);
            using var zip = ZipFile.OpenRead(path);
            using var xml = zip.GetEntry("mechanismDescription_v2.xml")!.Open();
            var root = XElement.Load(xml);
            XNamespace assembly = root.Name.Namespace;
            XNamespace reference = "http://schemas.microsoft.com/2003/10/Serialization/";
            XNamespace instance = "http://www.w3.org/2001/XMLSchema-instance";
            XNamespace unity = "http://schemas.datacontract.org/2004/07/UnityEngine";
            var ids = root.DescendantsAndSelf().Where(e => e.Attribute(reference + "Id") != null)
                .ToDictionary(e => (string)e.Attribute(reference + "Id")!);
            XElement Child(XElement element, string name) => element.Elements().Single(e => e.Name.LocalName == name);
            XElement Resolve(XElement element) => element.Attribute(reference + "Ref") is { } id ? ids[id.Value] : element;
            var owner = Resolve(root.Element(assembly + "Mechanisms")!.Elements().Single());
            XElement Part(string name) => Child(owner, "Nodes").Elements().Select(Resolve)
                .Single(part => Child(part, "Name").Value == name);
            XElement Skin(XElement part) => Resolve(Child(Resolve(Child(part, "VisualModel")), "SkinColor"));
            double[] Vector(XElement element) => "xyz".Select(key => (double)element.Element(unity + key.ToString())!).ToArray();
            double[] Color(XElement part) => "rgb".Select(key => (double)Skin(part).Element(unity + key.ToString())!).ToArray();
            var tilt = Part("Tilt");
            var dimension = Assert.Single(root.Element(assembly + "DrawingDimensions")!.Elements(assembly + "DrawingDimensionData"));
            Assert.Equal(Child(tilt, "GUID").Value, (string?)dimension.Element(assembly + "FirstNodeGuid"));
            Assert.True((bool)dimension.Element(assembly + "SecondNodeGuid")!.Attribute(instance + "nil")!);
            Assert.Equal(new double[] { -3, 2, 1 }, Vector(dimension.Element(assembly + "FirstLocalPoint")!));
            Assert.Equal(new double[] { 4, 5, 6 }, Vector(dimension.Element(assembly + "FirstWorldPoint")!));
            Assert.Equal(new double[] { 7, 8, 9 }, Vector(dimension.Element(assembly + "SecondWorldPoint")!));
            Assert.Equal(1, (int)dimension.Element(assembly + "View")!);
            Assert.Equal(2, (int)dimension.Element(assembly + "Orientation")!);
            Assert.Equal(12, (double)dimension.Element(assembly + "Offset")!);
            Assert.Equal(1.5, (double)dimension.Element(assembly + "LineWidth")!);
            Assert.Equal(4, (double)dimension.Element(assembly + "TextSize")!);
            Assert.Equal("#123456", (string?)dimension.Element(assembly + "LineColor"));
            Assert.Equal("#ABCDEF", (string?)dimension.Element(assembly + "TextColor"));
            Assert.Equal(new double[] { 0.6, 0.6, 0.6 }, Color(Part("Base")));
            Assert.Equal(new double[] { 0.25, 0.5, 0.75 }, Color(tilt));
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }
}
