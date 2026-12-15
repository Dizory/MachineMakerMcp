using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class KinematicVisualTests
{
    [Fact]
    public void ReadsInstalledPaletteFormatAndAppliesColorsByMechanismRole()
    {
        var palettes = KinematicPalettes.Parse("""
            {
              "Skins": [
                {"Name":"Removable","FirstNodeColorStr":"F00","LastNodeColorStr":"00F","DefaultColorStr":"0F0",},
                {"Name":"Removable","SupportedInAssemblyMode":1,"FirstNodeColorStr":"00FF00",
                 "AxisXColorStr":"0000FF","AdditionalAxesColors":["FF0000",],},
              ],
            }
            """u8.ToArray());
        using var request = JsonDocument.Parse("""{"palette":"Removable","nodes":[{"id":"B","color":"model"}]}""");
        var machine = XElement.Parse("""
            <SCType ID="M" Type="AbstractMachine"><Group DefaultValue="Milling"/><Schema>
              <SCType ID="X" Type="TMachineAxis"><AxisType DefaultValue="Linear"/>
                <Direction><X DefaultValue="-1"/><Y DefaultValue="0"/><Z DefaultValue="0"/></Direction>
              </SCType>
              <SCType ID="A" Type="TMachineAxis"><AxisType DefaultValue="Rotary"/></SCType>
              <SCType ID="B" Type="TMachineAxis"><AxisType DefaultValue="Rotary"/></SCType>
              <SCType ID="Casing" Type="TMachineNode"/>
            </Schema></SCType>
            """);
        KinematicVisual.Apply(machine, request.RootElement, palettes: palettes);
        var schema = machine.Element("Schema")!;
        Assert.Equal(new[] { "0", "1", "0" }, Color(schema));
        Assert.Equal(new[] { "0", "0", "1" }, Color(Node(schema, "X")));
        Assert.Equal(new[] { "1", "0", "0" }, Color(Node(schema, "A")));
        Assert.Equal(new[] { "1", "1", "1" }, Color(Node(schema, "Casing")));
        Assert.Equal("True", (string?)Node(schema, "B").Element("VisualProperties")!.Attribute("Use3DModelColors"));

        var robot = XElement.Parse("""
            <SCType ID="R" Type="AbstractMachine"><Group DefaultValue="Robot"/><Schema>
              <SCType ID="Rail" Type="TMachineAxis"><SCType ID="RobotFrame" Type="TMachineNode"/></SCType>
            </Schema></SCType>
            """);
        var rail = Node(robot.Element("Schema")!, "Rail");
        var frame = Node(rail, "RobotFrame");
        var current = frame;
        for (int i = 1; i <= 6; i++)
        {
            var joint = new XElement("SCType", new XAttribute("ID", "AxisA" + i), new XAttribute("Type", "TMachineAxis"),
                new XElement("AxisType", new XAttribute("DefaultValue", "Rotary")));
            current.Add(joint);
            current = joint;
        }
        using var robotRequest = JsonDocument.Parse("""{"palette":"Removable"}""");
        KinematicVisual.Apply(robot, robotRequest.RootElement, palettes: palettes);
        Assert.Null(rail.Element("VisualProperties"));
        Assert.Equal(new[] { "1", "0", "0" }, Color(frame));
        Assert.Equal(new[] { "0", "1", "0" }, Color(Node(frame, "AxisA1")));
        Assert.Equal(new[] { "0", "0", "1" }, Color(current));

        static XElement Node(XElement parent, string id) => parent.Elements("SCType").Single(e => (string?)e.Attribute("ID") == id);
        static string[] Color(XElement node) => node.Element("VisualProperties")!.Element("Color")!.Elements()
            .Select(e => (string)e.Attribute("DefaultValue")!).ToArray();
    }

    [Fact]
    public void WritesMachineMakerColorsAndCanRestoreModelMaterialsPerNode()
    {
        var machine = XElement.Parse("""
            <SCType ID="M" Type="AbstractMachine"><Schema>
              <SCType ID="Head" Type="TMachineNode">
                <VisualProperties Use3DModelColors="True"><Transparence DefaultValue="0.25"/></VisualProperties>
                <SCType ID="Slide" Type="TMachineAxis">
                  <ImageFile DefaultValue="Images\Slide.osd"/>
                  <VisualProperties><Color><R DefaultValue="[PartColor]"/></Color></VisualProperties>
                </SCType>
              </SCType>
            </Schema></SCType>
            """);
        var initial = JsonSerializer.SerializeToElement(KinematicVisual.Describe(machine));
        Assert.Equal(1, initial.GetProperty("nodes").GetArrayLength());

        using var request = JsonDocument.Parse("""
            {"color":[0.3,0.2,0.1],"nodes":[{"id":"Schema/Head/Slide","color":"model"}]}
            """);
        KinematicVisual.Apply(machine, request.RootElement);
        var head = machine.Element("Schema")!.Element("SCType")!;
        var visual = head.Element("VisualProperties")!;
        Assert.Null(visual.Attribute("Use3DModelColors"));
        Assert.Equal("0.25", (string?)visual.Element("Transparence")!.Attribute("DefaultValue"));
        Assert.True(XNode.DeepEquals(XElement.Parse("""
            <Color><R DefaultValue="0.3"/><G DefaultValue="0.2"/><B DefaultValue="0.1"/></Color>
            """), visual.Element("Color")));
        var slide = head.Element("SCType")!;
        Assert.Equal("Images\\Slide.osd", (string?)slide.Element("ImageFile")!.Attribute("DefaultValue"));
        Assert.Equal("True", (string?)slide.Element("VisualProperties")!.Attribute("Use3DModelColors"));
        Assert.Null(slide.Element("VisualProperties")!.Element("Color"));

        var before = new XElement(machine);
        using var invalid = JsonDocument.Parse("""
            {"color":"model","nodes":[{"id":"Slide","color":[0.6,0.6,0.6]}]}
            """);
        Assert.Throws<McpException>(() => KinematicVisual.Apply(machine, invalid.RootElement));
        Assert.True(XNode.DeepEquals(before, machine));
    }
}
