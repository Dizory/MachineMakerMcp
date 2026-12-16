using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveSwissTests
{
    [Fact]
    public async Task WritesSwissTypeAWithTypedSpindlesAndAllToolGroups()
    {
        using var input = JsonDocument.Parse("""
            {"name":"Synthetic Swiss archive","swiss":{
              "layout":"A","maxD":30,"maxZ":100,"thickness":12,"bCenter":[1,2,3],
              "axes":{
                "X1":{"min":-10,"max":10},"Y1":{"min":-10,"max":10},
                "X2":{"min":-10,"max":10},"Y2":{"min":-10,"max":10},
                "Z1":{"min":-10,"max":10},"C1":{"min":-180,"max":180},
                "Z2":{"min":0,"max":100},"C2":{"min":-180,"max":180},
                "B":{"min":0,"max":90}
              },
              "tools":[
                 {"group":"LatheTools","slot":4,"number":14,"origin":[3,4,5]},
                 {"group":"ODDriveTools","slot":1,"number":21,"origin":[1,2,3]},
                 {"group":"AxialTools","slot":3,"number":33,"origin":[2,4,6]},
                 {"group":"CounterTools","slot":2,"number":42,"origin":[1,2,3]},
                 {"group":"SubTools","slot":1,"number":51,"origin":[2,3,4]}
              ]
            },"toolChange":{"positions":{"X1":0,"Y1":0}}}
            """);
        using var output = JsonDocument.Parse(await OsdTools.CreateMmmMechanism(input.RootElement, CancellationToken.None));
        var result = output.RootElement;
        string path = result.GetProperty("path").GetString()!;
        try
        {
            Assert.True(result.GetProperty("archiveVerified").GetBoolean());
            using var zip = ZipFile.OpenRead(path);
            using var stream = zip.GetEntry("mechanismDescription_v2.xml")!.Open();
            var root = XElement.Load(stream);
            XNamespace reference = "http://schemas.microsoft.com/2003/10/Serialization/";
            XNamespace instance = "http://www.w3.org/2001/XMLSchema-instance";
            var ids = root.DescendantsAndSelf().Where(e => e.Attribute(reference + "Id") != null)
                .ToDictionary(e => (string)e.Attribute(reference + "Id")!);
            XElement Child(XElement element, string name) => element.Elements().Single(e => e.Name.LocalName == name);
            XElement Resolve(XElement element) => element.Attribute(reference + "Ref") is { } id ? ids[id.Value] : element;
            XElement Named(string name) => root.Descendants().Single(e => e.Name.LocalName == "Name" && e.Value == name).Parent!;
            Assert.EndsWith("SwissType2FBMachine", (string?)root.Attribute(instance + "type"));
            Assert.Same(Named("AxisB"), Resolve(Child(root, "B")));
            var tiltMatrix = Child(Child(Named("AxisB"), "Location"), "Matrix");
            Assert.Equal(1d, (double)Child(tiltMatrix, "m02"), 10);
            Assert.Equal(0d, (double)Child(tiltMatrix, "m22"), 10);
            Assert.Same(Named("MainSpindle"), Resolve(Child(root, "MainSpindle")));
            Assert.Same(Named("SubSpindle"), Resolve(Child(root, "SubSpindle")));
            Assert.Equal("LeftLatheSpindle", Child(Named("MainSpindle"), "HolderType").Value);
            Assert.Equal("RightLatheSpindle", Child(Named("SubSpindle"), "HolderType").Value);
            Assert.Equal("12", Child(root, "AxialToolsThickness").Value);
            Assert.Equal("14", Child(Named("LatheToolsTool4"), "N").Value);
            Assert.Equal("21", Child(Named("ODDriveToolsTool1"), "N").Value);
            Assert.Equal("33", Child(Named("AxialToolsTool3"), "N").Value);
            Assert.Equal("42", Child(Named("CounterToolsTool2"), "N").Value);
            Assert.Equal("51", Child(Named("SubToolsTool1"), "N").Value);
            var position = Child(Child(Named("AxialToolsTool3"), "Location"), "Position");
            Assert.Equal("-4", Child(position, "x").Value);
            Assert.Equal("-2", Child(position, "y").Value);
            Assert.Equal("-6", Child(position, "z").Value);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Theory]
    [InlineData("B", "X1", "Y1", 1, 0)]
    [InlineData("C", "X1", "Y1", 0, 1)]
    [InlineData("D", "X1", "Y1", 1, 1)]
    [InlineData("JSL", "Y1", "X1", 1, 0)]
    public async Task WritesAdditionalSwissLayoutWithManualB(
        string layout, string x1Address, string y1Address, int x2DirectionX, int y2DirectionY)
    {
        using var input = JsonDocument.Parse("""
            {"name":"Synthetic alternate Swiss layout","swiss":{
              "layout":"LAYOUT","maxD":30,"maxZ":100,"thickness":12,"bCenter":[1,2,3],
              "axes":{
                "X1":{"min":-10,"max":10},"Y1":{"min":-10,"max":10},
                "X2":{"min":-10,"max":10},"Y2":{"min":-10,"max":10},
                "Z1":{"min":-10,"max":10},"C1":{"min":-180,"max":180},
                "Z2":{"min":0,"max":100},"C2":{"min":-180,"max":180},
                "B":{"min":0,"max":90,"home":20,"design":15,"control":"Manual","increment":0.5,"hasBrake":true}
              },
              "tools":[{"group":"AxialTools","slot":3,"number":33,"origin":[2,4,6]}]
            },"toolChange":{"positions":{"X1":0,"Y1":0}}}
            """.Replace("LAYOUT", layout, StringComparison.Ordinal));
        using var result = JsonDocument.Parse(await OsdTools.CreateMmmMechanism(input.RootElement, CancellationToken.None));
        string path = result.RootElement.GetProperty("path").GetString()!;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            using var stream = zip.GetEntry("mechanismDescription_v2.xml")!.Open();
            var root = XElement.Load(stream);
            XNamespace reference = "http://schemas.microsoft.com/2003/10/Serialization/";
            var ids = root.DescendantsAndSelf().Where(e => e.Attribute(reference + "Id") != null)
                .ToDictionary(e => (string)e.Attribute(reference + "Id")!);
            XElement Child(XElement element, string name) => element.Elements().Single(e => e.Name.LocalName == name);
            XElement Resolve(XElement element) => element.Attribute(reference + "Ref") is { } id ? ids[id.Value] : element;
            XElement Axis(string role) => Resolve(Child(root, role));
            XElement Parameters(string role) => Resolve(Child(Axis(role), "AxisParameters"));
            XElement Incoming(XElement part) => Resolve(Child(part, "ConnectionPlaces").Elements().First());
            XElement Connection(XElement part) => Resolve(Child(Incoming(part), "Connection"));
            XElement ParentPart(XElement part) => Resolve(Child(Resolve(Child(Connection(part), "Parent")), "Owner"));
            string Address(string role) => Child(Parameters(role), "Address").Value;

            Assert.Equal(x1Address, Address("X1"));
            Assert.Equal(y1Address, Address("Y1"));
            Assert.Equal(x2DirectionX, (int)Child(Child(Connection(Axis("X2")), "Direction"), "x"));
            Assert.Equal(y2DirectionY, (int)Child(Child(Connection(Axis("Y2")), "Direction"), "y"));
            Assert.Equal("Manual", Child(Parameters("B"), "Control").Value);
            Assert.True((bool)Child(Parameters("B"), "HasBrake"));
            Assert.Equal(0.5, (double)Child(Parameters("B"), "Increment"));
            Assert.Equal(20, (double)Child(Connection(Axis("B")), "Home"));
            Assert.Equal(15, (double)Child(Connection(Axis("B")), "DesignTimeValue"));
            Assert.Equal(90, (double)Child(Connection(Axis("B")), "Max"));
            Assert.Same(Axis("X1"), ParentPart(Axis("B")));
            var block = Resolve(Child(root, "BTools1BlockNode"));
            Assert.Same(Axis("B"), ParentPart(block));
            var slot = root.Descendants().Single(e => e.Name.LocalName == "Name" && e.Value == "AxialToolsTool3").Parent!;
            Assert.Same(block, ParentPart(slot));
            Assert.Equal(layout == "JSL" ? "AxisY1" : "AxisX1", Child(slot, "XAxisId").Value);
            Assert.Equal(layout == "JSL" ? "AxisX1" : "AxisY1", Child(slot, "YAxisId").Value);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }
}
