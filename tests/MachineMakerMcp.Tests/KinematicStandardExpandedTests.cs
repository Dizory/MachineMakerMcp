using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicStandardExpandedTests
{
    [Fact]
    public void ExpandedSwissCopiesLocalTypesAndExpressionsWithoutInstallationReferences()
    {
        var source = XElement.Parse("""
            <SCCollection>
              <SCType ID="TODTurnTool" Type="TLatheCutterHolder">
                <Channel DefaultValue="0"/>
              </SCType>
              <SCType ID="SwissLathe2ChannelTemplate" Type="AbstractMachine">
                <Group DefaultValue="LatheMilling"/>
                <MachineDimensions>
                  <SCType ID="MaxD" Type="Double" DefaultValue="40"/>
                </MachineDimensions>
                <MachineStateParameters>
                  <SCType ID="AxisXPos" Type="TAxisXPosition"/>
                </MachineStateParameters>
                <Schema>
                  <SCType ID="AxisX" Type="TToolAxisX">
                    <ImageFile DefaultValue="Private.osd" CHFileName="Private.ch"/>
                    <SCType ID="Tool" Type="TODTurnTool">
                      <Channel DefaultValue="1"/>
                      <Matrix><SCType ID="Translate" Type="TTranslateX" DefaultValue="[MachineDimensions.MaxD]"/></Matrix>
                    </SCType>
                  </SCType>
                </Schema>
              </SCType>
            </SCCollection>
            """);
        var stock = source.Elements().Last();
        var doc = KinematicStandard.ProjectExpanded(stock, "Expanded", "Draft", Guid.Empty);
        var machine = KinematicTemplateEditor.Validate(doc, "Draft");
        var axis = machine.Element("Schema")!.Element("SCType")!;
        var holder = axis.Element("SCType")!;
        Assert.Equal("TLatheCutterHolder", (string?)holder.Attribute("Type"));
        Assert.Equal("1", Value(holder.Element("Channel")));
        Assert.Equal("[MachineDimensions.MaxD]", Value(holder.Element("Matrix")!.Element("SCType")));
        Assert.Equal("AxisXPos", Value(axis.Element("ParameterName")));
        Assert.Equal("X", Value(machine.Element("MachineStateParameters")!.Element("SCType")!.Element("Address")));
        Assert.DoesNotContain("Private", doc.ToString());
        var inspection = JsonSerializer.SerializeToElement(OsdTools.DescribeKinematicTemplate(
            doc, machine, new { expand = true }, 0, 100, expandedStandard: true), JsonSerializerOptions.Web);
        Assert.Contains(inspection.GetProperty("fields").EnumerateArray(),
            e => e.GetProperty("path").GetString() == "MachineDimensions/MaxD");
        Assert.DoesNotContain(inspection.GetProperty("fields").EnumerateArray(),
            e => e.GetProperty("path").GetString()!.Contains("Translate"));
        stock.Element("Schema")!.Add(new XElement("SCType", new XAttribute("ID", "Unknown"),
            new XAttribute("Type", "UnrecognizedMotion")));
        Assert.Throws<McpException>(() => KinematicStandard.ProjectExpanded(stock, "Expanded", "Draft", Guid.Empty));

        static string? Value(XElement? element) => (string?)element?.Attribute("DefaultValue");
    }
}
