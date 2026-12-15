using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicClonesTests
{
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

    private static double Transform(XElement element, string type) =>
        (double?)element.Element("Matrix")!.Elements("SCType").SingleOrDefault(e => (string?)e.Attribute("Type") == type)
            ?.Attribute("DefaultValue") ?? 0;

    private static XElement Child(XElement element, string id) =>
        element.Elements("SCType").Single(child => (string?)child.Attribute("ID") == id);

    private static string? Value(XElement element) => (string?)element.Attribute("DefaultValue");
}
