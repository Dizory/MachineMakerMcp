using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class KinematicStandardTests
{
    [Fact]
    public void StandardProjectionInheritsStockAndWritesOnlyExplicitOverrides()
    {
        var stock = XElement.Parse("""
            <SCType ID="AbstractMillMachine" Type="AbstractMachine">
              <Image DefaultValue="Private.png" />
              <MachineStateParameters>
                <SCType ID="AxisXPos" Type="TAxisXPosition">
                  <Min DefaultValue="-20" /><Max DefaultValue="20" /><Priority DefaultValue="100" />
                </SCType>
              </MachineStateParameters>
              <Schema>
                <SCType ID="Carrier" Type="TMachineNode">
                  <SCType ID="AxisX" Type="TToolAxisX"><ImageFile DefaultValue="Private.osd" CHFileName="Private.ch" /></SCType>
                </SCType>
              </Schema>
            </SCType>
            """);
        using var request = JsonDocument.Parse("""
            {"axes":[{"id":"AxisXPos","min":-10,"max":10,"home":1,"control":"Manual"}],"images":{}}
            """);
        var root = request.RootElement;
        var guid = Guid.NewGuid();
        var result = KinematicStandard.Project(stock, "AbstractMillMachine", "Sample", "Sample", guid,
            root.GetProperty("axes"), root.GetProperty("images"));
        var machine = result.Root!.Element("SCType")!;
        Assert.Equal("AbstractMillMachine", (string?)machine.Attribute("Type"));
        var axis = machine.Element("MachineStateParameters")!.Element("AxisXPos")!;
        Assert.Null(axis.Attribute("Type"));
        Assert.Null(axis.Element("Priority"));
        Assert.Equal("Manual", (string?)axis.Element("AxisControl")!.Attribute("DefaultValue"));
        Assert.Equal("1", (string?)axis.Element("InitialValue")!.Attribute("DefaultValue"));
        Assert.Equal("", (string?)machine.Element("Schema")!.Element("Carrier")!.Element("AxisX")!
            .Element("ImageFile")!.Attribute("DefaultValue"));
        Assert.DoesNotContain("Private", result.ToString());

        using var invalid = JsonDocument.Parse("""[{"id":"AxisXPos","min":-10}]""");
        Assert.Throws<McpException>(() => KinematicStandard.Project(stock, "AbstractMillMachine", "Sample", "Sample",
            guid, invalid.RootElement, root.GetProperty("images")));
    }
}
