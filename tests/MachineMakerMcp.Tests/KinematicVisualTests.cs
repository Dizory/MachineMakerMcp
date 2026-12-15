using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class KinematicVisualTests
{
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
