using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissLinearLimitXmlTests
{
    [Fact]
    public void OrdinaryAuditDoesNotSubstituteMaxZForTheExplicitZ2Maximum()
    {
        // Only the reported parameter combination, not a reconstruction of another machine.
        var machine = XElement.Parse("""
            <SCType Type="SwissLathe2ChannelTemplate">
              <MachineDimensions><MaxZ DefaultValue="-180"/></MachineDimensions>
              <MachineStateParameters><AxisZ2Pos>
                <Enabled DefaultValue="True"/><Min DefaultValue="-180"/><Max DefaultValue="1"/>
                <InitialValue DefaultValue="-180"/><DesignTimeValue DefaultValue="-180"/>
              </AxisZ2Pos></MachineStateParameters>
            </SCType>
            """);
        var z2 = OsdTools.ReadSwissAxisParameters(machine).Single(row => row.Axis == "Z2");
        Assert.Equal("ok", z2.Status);
        Assert.Equal(-180, z2.Min);
        Assert.Equal(1, z2.Max);
        Assert.Equal(-180, z2.InitialValue);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<MaxZ ID='MaxZ' DefaultValue='20'/>")]
    public void AcceptsDirectLimitsAndY2DimensionSwitch(string maxZ)
    {
        var machine = Machine(
            "<Y2Axis ID='Y2Axis' DefaultValue='True'/>" + maxZ,
            y2Extra: "<DesignTimeValue DefaultValue='0'/>");

        Limits().VerifyXml(machine);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<Y2Axis DefaultValue='False'/>")]
    [InlineData("<Wrapper><Y2Axis DefaultValue='True'/></Wrapper>")]
    [InlineData("<Y2Axis DefaultValue='True'/><Y2Axis DefaultValue='True'/>")]
    [InlineData("<Y2Axis ID='Other' DefaultValue='True'/>")]
    [InlineData("<Y2Axis DefaultValue='True'/><SCType ID='Y2Axis'/>")]
    public void RejectsY2WithoutUnambiguousDirectTrueDimensionSwitch(string dimensions)
    {
        var machine = Machine(dimensions, y2Extra: "<Enabled DefaultValue='True'/>");

        Assert.Throws<McpException>(() => Limits().VerifyXml(machine));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<Enabled DefaultValue='False'/>")]
    [InlineData("<Wrapper><Enabled DefaultValue='True'/></Wrapper>")]
    [InlineData("<Enabled DefaultValue='True'/><Enabled DefaultValue='True'/>")]
    [InlineData("<Enabled ID='Other' DefaultValue='True'/>")]
    [InlineData("<Enabled DefaultValue='True'/><SCType ID='Enabled'/>")]
    public void RejectsZ2WithoutUnambiguousDirectTrueEnabled(string enabled)
    {
        var machine = Machine("<Y2Axis DefaultValue='True'/>", z2Enabled: enabled);

        Assert.Throws<McpException>(() => Limits().VerifyXml(machine));
    }

    [Theory]
    [InlineData("Y2", "Min", "<Min DefaultValue='-9'/>")]
    [InlineData("Z2", "Max", "<Max DefaultValue='140.5'/>")]
    [InlineData("Z2", "Max", "<Wrapper><Max DefaultValue='20'/></Wrapper>")]
    [InlineData("Z2", "Max", "<Max DefaultValue='20'/><Max DefaultValue='20'/>")]
    [InlineData("Z2", "Max", "<Max DefaultValue='20'/><SCType ID='Max'/>")]
    [InlineData("Y2", "InitialValue", "<InitialValue DefaultValue='1'/>")]
    [InlineData("Y2", "InitialValue", "<InitialValue DefaultValue='0'/><DesignTimeValue DefaultValue='1'/>")]
    public void RejectsIncorrectOrAmbiguousAxisValues(string role, string field, string replacement)
    {
        var machine = Machine("<Y2Axis DefaultValue='True'/>");
        var axis = machine.Element("MachineStateParameters")!.Element($"Axis{role}Pos")!;
        axis.Element(field)!.ReplaceWith(XElement.Parse($"<Values>{replacement}</Values>").Elements());

        Assert.Throws<McpException>(() => Limits().VerifyXml(machine));
    }

    [Theory]
    [InlineData("<MaxZ DefaultValue='140.5'/>")]
    [InlineData("<MaxZ DefaultValue='-120.5'/>")]
    [InlineData("<MaxZ DefaultValue='20'/><MaxZ DefaultValue='20'/>")]
    [InlineData("<MaxZ ID='Other' DefaultValue='20'/>")]
    public void RejectsTravelLengthOrAmbiguousMaxZForAsymmetricRange(string maxZ)
    {
        var machine = Machine("<Y2Axis DefaultValue='True'/>" + maxZ);

        Assert.Throws<McpException>(() => Limits().VerifyXml(machine));
    }

    [Theory]
    [InlineData("MachineStateParameters")]
    [InlineData("MachineDimensions")]
    [InlineData("AxisY2Pos")]
    [InlineData("AxisZ2Pos")]
    public void RejectsConflictingIdsForRequiredContainers(string name)
    {
        var machine = Machine("<Y2Axis DefaultValue='True'/>");
        var container = machine.Descendants(name).Single();
        container.AddAfterSelf(new XElement("SCType", new XAttribute("ID", name)));

        Assert.Throws<McpException>(() => Limits().VerifyXml(machine));
    }

    private static SwissLinearLimits Limits()
    {
        using var document = JsonDocument.Parse(
            """[{"role":"Y2","min":-10,"max":5},{"role":"Z2","min":-120.5,"max":20}]""");
        return SwissLinearLimits.Parse(document.RootElement);
    }

    private static XElement Machine(
        string dimensions, string y2Extra = "", string z2Enabled = "<Enabled DefaultValue='True'/>") =>
        XElement.Parse($"""
            <SCType Type="SwissLathe2ChannelTemplate">
              <MachineStateParameters>
                <AxisY2Pos>
                  <Min DefaultValue="-10"/>
                  <Max DefaultValue="5"/>
                  <InitialValue DefaultValue="0"/>
                  {y2Extra}
                </AxisY2Pos>
                <AxisZ2Pos>
                  <Min DefaultValue="-120.5"/>
                  <Max DefaultValue="20"/>
                  <InitialValue DefaultValue="0"/>
                  {z2Enabled}
                </AxisZ2Pos>
              </MachineStateParameters>
              <MachineDimensions>{dimensions}</MachineDimensions>
            </SCType>
            """);
}
