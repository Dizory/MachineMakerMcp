using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class PortableAutonomousCompilationTests
{
    [Fact]
    public async Task FreezesAnAuthoredDerivativeOfAnAutonomousLayout()
    {
        var declarations = JsonSerializer.SerializeToElement(new
        {
            schema = "mm.template-declarations/1", entry = "ShopMill",
            sources = new[] { new { xml = """
                <SCCollection>
                  <SCType ID="ShopMillBase" Type="FactoryMill">
                    <ShopProperty Type="Double" DefaultValue="12" InchDefaultValue="0.5"/>
                  </SCType>
                  <SCType ID="ShopMill" Type="ShopMillBase">
                    <ShopProperty Caption="Travel"/>
                  </SCType>
                </SCCollection>
                """ } }
        });
        var source = JsonSerializer.SerializeToElement(new
        {
            selection = "Autonomous/AbstractMillMachine", id = "FactoryMill",
            properties = new { arcs = new { enabled = true } }
        });
        var edits = JsonSerializer.SerializeToElement(new[] { new { path = "ShopProperty", value = 24 } });
        using var compiled = JsonDocument.Parse(await OsdTools.CompileTemplateDeclarations(declarations, source, edits));
        var portable = compiled.RootElement.GetProperty("template").GetProperty("declarations");
        Assert.False(portable.TryGetProperty("root", out _));
        var output = await KinematicStandard.ExpandDeclarations(portable, default);
        var machine = output.Root!.Element("SCType")!;
        Assert.Equal("AbstractMachine", (string?)machine.Attribute("Type"));
        Assert.Equal("24", (string?)machine.Element("ShopProperty")!.Attribute("DefaultValue"));
        Assert.Equal("0.5", (string?)machine.Element("ShopProperty")!.Attribute("InchDefaultValue"));
        Assert.Equal("True", (string?)Assert.Single(machine.Descendants("UseArc")).Attribute("DefaultValue"));
        Assert.Contains(KinematicStandard.DeclarationProperties(machine), field => field.Path == "ControlData.UseArc");
        Assert.NotEmpty(machine.Element("Schema")!.Elements("SCType"));
    }
}
