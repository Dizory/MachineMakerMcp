using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicRobotVisualRotationTests
{
    [Fact]
    public void WritesOneFixedXyzVisualRotationAndKeepsExistingTransforms()
    {
        var machine = XElement.Parse("""
            <SCType ID="Robot" Type="AbstractMachine">
              <Group DefaultValue="Robot" />
              <Schema>
                <SCType ID="Wrist" Type="TMachineAxis">
                  <Matrix><SCType ID="T1" Type="TRotateZ" DefaultValue="30" /></Matrix>
                  <VisualProperties>
                    <VisMatrix><SCType ID="T0" Type="TTranslateX" DefaultValue="100" /></VisMatrix>
                  </VisualProperties>
                </SCType>
              </Schema>
            </SCType>
            """);
        var wrist = machine.Element("Schema")!.Element("SCType")!;
        var physical = new XElement(wrist.Element("Matrix")!);
        var visual = wrist.Element("VisualProperties")!.Element("VisMatrix")!;
        var nativeTransform = new XElement(visual.Element("SCType")!);

        OsdTools.ApplyRobotVisualRotation(machine, wrist, JsonSerializer.SerializeToElement(new[] { 10, 20, 30 }));
        OsdTools.ApplyRobotVisualRotation(machine, wrist, JsonSerializer.SerializeToElement(new[] { 0, -90, 45 }));

        var expected = XElement.Parse("""
            <SCType ID="McpVisualRotation" Type="TComplexTransformation3d">
              <Rotation>
                <Convention DefaultValue="FixedXYZ" />
                <R1 DefaultValue="0" /><R2 DefaultValue="-90" /><R3 DefaultValue="45" />
              </Rotation>
            </SCType>
            """);
        Assert.True(XNode.DeepEquals(physical, wrist.Element("Matrix")));
        var transforms = visual.Elements().ToArray();
        Assert.Equal(2, transforms.Length);
        Assert.True(XNode.DeepEquals(nativeTransform, transforms[0]));
        Assert.True(XNode.DeepEquals(expected, transforms[1]));
        machine.Element("Group")!.SetAttributeValue("DefaultValue", "Milling");
        Assert.Throws<McpException>(() =>
            OsdTools.ApplyRobotVisualRotation(machine, wrist, JsonSerializer.SerializeToElement(new[] { 0, 0, 0 })));
        Assert.True(XNode.DeepEquals(expected, transforms[1]));
    }
}
