using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class KinematicAssemblyTests
{
    [Fact]
    public void WritesMachineMakerRobotCouplingsWithoutOverwritingOtherSettings()
    {
        var machine = XElement.Parse("""
            <SCType ID="R" Type="AbstractMachine">
              <Group DefaultValue="Robot" />
              <ControlData><UseArc DefaultValue="True"/><IsConnected56Joints DefaultValue="True"/></ControlData>
            </SCType>
            """);
        using var request = JsonDocument.Parse("""{"parallelJoints23":true,"connectedJoints34":false,"connectedJoints46":true}""");
        KinematicAssembly.Apply(machine, request.RootElement);
        var control = machine.Element("ControlData")!;
        var expected = XElement.Parse("""
            <ControlData>
              <UseArc DefaultValue="True" />
              <IsConnected56Joints DefaultValue="True" />
              <IsParallelJoints23 DefaultValue="True" />
              <SCType ID="IsConnected34Joints" Type="String" Caption="IsConnected34Joints" Enabled="False" DefaultValue="False" />
              <IsConnected46Joints DefaultValue="True" />
            </ControlData>
            """);
        Assert.True(XNode.DeepEquals(expected, control));
        var described = JsonSerializer.SerializeToElement(KinematicAssembly.Describe(machine));
        Assert.True(described.GetProperty("connectedJoints56").GetBoolean());
        Assert.False(described.GetProperty("connectedJoints34").GetBoolean());

        using var invalid = JsonDocument.Parse("""{"parallelJoints23":false,"connectedJoints34":"True"}""");
        Assert.Throws<McpException>(() => KinematicAssembly.Apply(machine, invalid.RootElement));
        Assert.True(XNode.DeepEquals(expected, control));
        machine.Element("Group")!.SetAttributeValue("DefaultValue", "Milling");
        Assert.Throws<McpException>(() => KinematicAssembly.Apply(machine, request.RootElement));
        Assert.Null(KinematicAssembly.Describe(machine));
    }
}
