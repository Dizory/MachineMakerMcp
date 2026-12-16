using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicClonesTests
{
    [Fact]
    public async Task MovingBranchSharesFeedButHasItsOwnSpindleAndLocalCopyOfTheModel()
    {
        var mesh = new KinematicSolidMesh();
        mesh.Box([0,0,0], [1,2,3]);
        var bytes = mesh.Encode([0.3,0.5,0.8], default);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".osd");
        await File.WriteAllBytesAsync(path, bytes);
        var image = new { path, sha256 = OsdTools.Hash(bytes) };
        var nodes = new object[]
        {
            new { kind = "base", id = "Base" },
            new { kind = "linear", id = "Slide", parent = "Base", address = "X", min = 0, max = 60,
                direction = new[]{1,0,0}, origin = new[]{20,0,0}, image },
            new { kind = "rotary", id = "Spindle", parent = "Slide", address = "C", unlimited = true,
                direction = new[]{0,0,1} }
        };
        using var source = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(
            JsonSerializer.SerializeToElement(new { name = "Pair", nodes })));
        var template = new { path = source.RootElement.GetProperty("path").GetString(),
            sha256 = source.RootElement.GetProperty("sourceSha256").GetString() };
        var edits = new[] { new { op = "clone", id = "Slide", count = 1, reuseImages = true,
            axes = new[] { new { Slide = "shared", Spindle = new { parameter = "OtherC", address = "C2" } } } } };
        var definition = JsonSerializer.SerializeToElement(new { name = "Shared feed", template,
            images = new { Slide = image }, edits });
        using var draft = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(definition));
        var xml = XDocument.Load(draft.RootElement.GetProperty("path").GetString()!);
        var schema = xml.Descendants("Schema").Single();
        Assert.Equal("SlidePos", Value(Child(schema, "Slide_1").Element("ParameterName")!));
        Assert.Equal("OtherC", Value(Child(Child(schema, "Slide_1"), "Spindle_1").Element("ParameterName")!));
        Assert.Equal(3, xml.Descendants("MachineStateParameters").Single().Elements().Count());
        var copyPath = Path.Combine(draft.RootElement.GetProperty("folder").GetString()!, "Images", "Slide_1.osd");
        Assert.Equal(bytes, await File.ReadAllBytesAsync(copyPath));
        using var preview = JsonDocument.Parse(await OsdTools.PreviewKinematicTemplate(definition,
            JsonSerializer.SerializeToElement(new { X = 5, C2 = 30 })));
        var poses = preview.RootElement.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("id").GetString()!);
        Assert.Equal(-25, poses["Slide_1"].GetProperty("coordinatesMm")[0].GetDouble(), 7);
        Assert.Equal(0, poses["Spindle"].GetProperty("position").GetDouble());
        Assert.Equal(30, poses["Spindle_1"].GetProperty("position").GetDouble());
    }

    [Fact]
    public void ClonesStaticBranchAroundItsNativeCenterAndRemapsHolders()
    {
        var schema = XElement.Parse("""
            <Schema>
              <SCType ID="Fixture" Type="TMachineNode">
                <Matrix>
                  <SCType ID="T1" Type="TTranslateX" DefaultValue="4"/>
                  <SCType ID="T2" Type="TTranslateY" DefaultValue="2"/>
                  <SCType ID="T3" Type="TTranslateZ" DefaultValue="3"/>
                </Matrix>
                <ImageFile DefaultValue="Images\Fixture.osd" CHFileName="Images\Fixture.ch"/>
                <SCType ID="CloneDuplicationCenterWrapper" Type="TMachineNode">
                  <SCType ID="CloneDuplicationCenter" Type="TComplexTransformation3d">
                    <Translation><X DefaultValue="1"/><Y DefaultValue="2"/><Z DefaultValue="3"/></Translation>
                    <Rotation><Convention DefaultValue="FixedXYZ"/><R1 DefaultValue="-90"/><R3 DefaultValue="27"/></Rotation>
                  </SCType>
                </SCType>
                <SCType ID="PartWorkpieceWrapper" Type="TMachineNode">
                  <SCType ID="Part" Type="TWorkpieceHolderNode"/>
                </SCType>
                <SCType ID="Tool" Type="TToolHolderNode">
                  <ToolNumber DefaultValue="7"/><ToolAxisID DefaultValue="Fixture"/><YAxisID DefaultValue="Feed"/>
                </SCType>
              </SCType>
              <SCType ID="Feed" Type="TToolAxisY"/>
              <SCType ID="AnotherTool" Type="TToolHolderNode"><ToolNumber DefaultValue="1"/></SCType>
            </Schema>
            """);
        var source = Child(schema, "Fixture");
        var before = new XElement(source);
        var input = JsonSerializer.SerializeToElement(new { count = 3 });
        var edits = KinematicTree.Fields(input, "edits.clone", "count", "center");
        KinematicClones.Apply(schema, source, edits, new HashSet<string>());
        Assert.True(XNode.DeepEquals(before, source));

        var first = Child(schema, "Fixture_1");
        var second = Child(schema, "Fixture_2");
        var third = Child(schema, "Fixture_3");
        Assert.Equal(90, Transform(first, "TRotateY"), 8);
        Assert.Equal(1, Transform(first, "TTranslateX"), 8);
        Assert.Equal(2, Transform(first, "TTranslateY"), 8);
        Assert.Equal(0, Transform(first, "TTranslateZ"), 8);
        Assert.Equal(-2, Transform(second, "TTranslateX"), 8);
        Assert.Equal(6, Transform(third, "TTranslateZ"), 8);
        Assert.Null(first.Attribute("IsClonedByNode"));
        Assert.DoesNotContain(first.Descendants(), node => (string?)node.Attribute("ID") == "CloneDuplicationCenterWrapper");
        Assert.Equal(@"Images\Fixture_1.osd", Value(first.Element("ImageFile")!));
        Assert.Null(first.Element("ImageFile")!.Attribute("CHFileName"));
        Assert.NotNull(Child(Child(first, "Part_1WorkpieceWrapper"), "Part_1"));
        var tool = Child(first, "Tool_1");
        Assert.Equal("2", Value(tool.Element("ToolNumber")!));
        Assert.Equal("Fixture_1", Value(tool.Element("ToolAxisID")!));
        Assert.Equal("Feed", Value(tool.Element("YAxisID")!));

        var clonedBefore = new XElement(schema);
        var error = Assert.Throws<McpException>(() => KinematicClones.Apply(schema, source, edits, new HashSet<string>()));
        Assert.Contains("duplicate or retired node", error.Message);
        Assert.True(XNode.DeepEquals(clonedBefore, schema));
    }

    [Fact]
    public void ClonesOffsetMovingBranchWithIndependentParameters()
    {
        var schema = XElement.Parse("""
            <Schema>
              <SCType ID="Fixture" Type="TMachineNode">
                <Matrix><SCType ID="T1" Type="TTranslateX" DefaultValue="4"/></Matrix>
                <SCType ID="Slide" Type="TMachineAxis">
                  <AxisType DefaultValue="Linear"/><ParameterName DefaultValue="SlidePos"/>
                  <Matrix><SCType ID="T1" Type="TTranslateZ" DefaultValue="6"/></Matrix>
                  <SCType ID="Spindle" Type="TMachineAxis">
                    <AxisType DefaultValue="Rotary"/><ParameterName DefaultValue="SpindlePos"/>
                    <SCType ID="Tool" Type="TToolHolderNode">
                      <SpindleParamID DefaultValue="SpindlePos"/><XAxisID DefaultValue="Slide"/>
                    </SCType>
                  </SCType>
                </SCType>
              </SCType>
            </Schema>
            """);
        var state = XElement.Parse("""
            <MachineStateParameters>
              <SCType ID="SlidePos" Type="TMachineStateParameter">
                <Address DefaultValue="X"/><Max DefaultValue="10"/>
              </SCType>
              <SCType ID="SpindlePos" Type="TMachineStateParameter"><Address DefaultValue="C"/></SCType>
            </MachineStateParameters>
            """);
        var source = Child(schema, "Fixture");
        var edits = KinematicTree.Fields(JsonSerializer.SerializeToElement(new
        {
            count = 2,
            axes = new[]
            {
                new { Slide = new { parameter = "Slide2Pos", address = "U" },
                    Spindle = new { parameter = "Spindle2Pos", address = "A" } },
                new { Slide = new { parameter = "Slide3Pos", address = "V" },
                    Spindle = new { parameter = "Spindle3Pos", address = "B" } }
            }
        }), "edits.clone", "count", "center", "axes");
        var schemaBefore = new XElement(schema);
        var existingAddress = Child(state, "SpindlePos").Element("Address")!;
        existingAddress.SetAttributeValue("DefaultValue", "v");
        var stateBefore = new XElement(state);
        Assert.Contains("duplicate or retired axis address", Assert.Throws<McpException>(() =>
            KinematicClones.Apply(schema, source, edits, new HashSet<string>(), state)).Message);
        Assert.True(XNode.DeepEquals(schemaBefore, schema));
        Assert.True(XNode.DeepEquals(stateBefore, state));
        existingAddress.SetAttributeValue("DefaultValue", "C");

        KinematicClones.Apply(schema, source, edits, new HashSet<string>(), state);

        var first = Child(schema, "Fixture_1");
        Assert.Equal(-2, Transform(first, "TTranslateX"), 8);
        Assert.Equal(2 * Math.Sqrt(3), Transform(first, "TTranslateY"), 8);
        Assert.Null(first.Attribute("IsClonedByNode"));
        var slide = Child(first, "Slide_1");
        var spindle = Child(slide, "Spindle_1");
        var tool = Child(spindle, "Tool_1");
        Assert.Equal(6, Transform(slide, "TTranslateZ"), 8);
        Assert.Equal("Slide2Pos", Value(slide.Element("ParameterName")!));
        Assert.Equal("Spindle2Pos", Value(spindle.Element("ParameterName")!));
        Assert.Equal("Spindle2Pos", Value(tool.Element("SpindleParamID")!));
        Assert.Equal("Slide_1", Value(tool.Element("XAxisID")!));
        Assert.Equal("10", Value(Child(state, "Slide2Pos").Element("Max")!));
        Assert.Equal("U", Value(Child(state, "Slide2Pos").Element("Address")!));
        Assert.Equal("V", Value(Child(state, "Slide3Pos").Element("Address")!));
        Assert.Equal("A", Value(Child(state, "Spindle2Pos").Element("Address")!));
        Assert.Equal("B", Value(Child(state, "Spindle3Pos").Element("Address")!));
    }

    private static double Transform(XElement element, string type) =>
        (double?)element.Element("Matrix")!.Elements("SCType").SingleOrDefault(e => (string?)e.Attribute("Type") == type)
            ?.Attribute("DefaultValue") ?? 0;

    private static XElement Child(XElement element, string id) =>
        element.Elements("SCType").Single(child => (string?)child.Attribute("ID") == id);

    private static string? Value(XElement element) => (string?)element.Attribute("DefaultValue");
}
