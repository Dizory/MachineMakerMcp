using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class KinematicFloorTests
{
    [Fact]
    public void WritesMachineMakerFloorAndPreservesPoseWhenDeactivated()
    {
        var machine = XElement.Parse("""
            <SCType ID="M" Type="AbstractMachine"><Schema><SCType ID="X" Type="TMachineAxis" /></Schema></SCType>
            """);
        Assert.Null(KinematicFloor.Describe(machine));
        using var request = JsonDocument.Parse("""{"origin":[12.5,-4,30],"rotation":[10,20,90],"toolActivated":true}""");
        KinematicFloor.Apply(machine, request.RootElement);

        var schema = machine.Element("Schema")!;
        var expected = XElement.Parse("""
            <SCType ID="FloorNode" Type="TMachineNode" Caption="Floor" IsFloor="True">
              <SCType ID="FloorCS" Type="TComplexTransformation3d" Caption="FloorCS" FloorCSToolActivated="True">
                <Translation><X DefaultValue="12.5"/><Y DefaultValue="-4"/><Z DefaultValue="30"/></Translation>
                <Rotation><Convention DefaultValue="FixedXYZ"/><R1 DefaultValue="10"/><R2 DefaultValue="20"/><R3 DefaultValue="90"/></Rotation>
              </SCType>
            </SCType>
            """);
        Assert.Equal(2, schema.Elements().Count());
        Assert.True(XNode.DeepEquals(expected, schema.Elements().Last()));

        using var toggle = JsonDocument.Parse("""{"toolActivated":false}""");
        KinematicFloor.Apply(machine, toggle.RootElement);
        expected.Element("SCType")!.Attribute("FloorCSToolActivated")!.Remove();
        Assert.True(XNode.DeepEquals(expected, schema.Elements().Last()));
        var described = JsonSerializer.SerializeToElement(KinematicFloor.Describe(machine));
        Assert.Equal(12.5, described.GetProperty("origin")[0].GetDouble());
        Assert.False(described.GetProperty("toolActivated").GetBoolean());

        using var invalid = JsonDocument.Parse("""{"origin":[12.5,"[AxisX]",30]}""");
        Assert.Throws<McpException>(() => KinematicFloor.Apply(machine, invalid.RootElement));
        Assert.True(XNode.DeepEquals(expected, schema.Elements().Last()));
    }
}
