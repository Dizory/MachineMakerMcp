using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public class KinematicStandardMillingTests
{
    [Fact]
    public void EmbeddedMillingProjectionPreservesTypedTreeAndMatrixOrder()
    {
        var template = XElement.Parse("""
            <SCType ID="SyntheticLayout" type="AbstractMachine">
              <Group DefaultValue="Milling"/>
              <MachineStateParameters>
                <SCType ID="FixtureAxisPos" type="TMachineStateParameter">
                  <Address DefaultValue="A"/><Min DefaultValue="-43"/><Max DefaultValue="43"/>
                </SCType>
              </MachineStateParameters>
              <Schema>
                <SCType ID="FixtureAxis" type="TMachineAxis" Caption="Source caption">
                  <AxisType DefaultValue="Rotary"/><ParameterName DefaultValue="FixtureAxisPos"/>
                  <Matrix>
                    <SCType ID="TranslateFirst" type="TTranslateX" DefaultValue="8"/>
                    <SCType ID="RotateSecond" Type="TRotateZ" DefaultValue="13"/>
                  </Matrix>
                  <SCType ID="FixtureTool" Type="TMillToolHolder"/>
                </SCType>
              </Schema>
            </SCType>
            """);
        using var images = JsonDocument.Parse("""{"FixtureAxis":{}}""");
        var result = KinematicStandard.ProjectMillingLayout(template, "Synthetic", "Draft", Guid.NewGuid(),
            images.RootElement);
        var machine = result.Root!.Element("SCType")!;
        Assert.Equal("AbstractMachine", (string?)machine.Attribute("Type"));
        var axis = machine.Element("Schema")!.Elements("SCType").Single(e => (string?)e.Attribute("ID") == "FixtureAxis");
        Assert.Equal("TMachineAxis", (string?)axis.Attribute("Type"));
        Assert.Equal("FixtureAxis", (string?)axis.Attribute("Caption"));
        Assert.Equal(new[] { "TTranslateX", "TRotateZ" },
            axis.Element("Matrix")!.Elements().Select(e => (string?)e.Attribute("Type")));
        Assert.Equal("8", (string?)axis.Element("Matrix")!.Elements().First().Attribute("DefaultValue"));
        Assert.Equal("FixtureAxisPos", (string?)axis.Element("ParameterName")!.Attribute("DefaultValue"));
        Assert.Equal("FixtureTool", (string?)axis.Element("SCType")!.Attribute("ID"));
        Assert.Equal("", (string?)axis.Element("ImageFile")!.Attribute("DefaultValue"));
    }
}
