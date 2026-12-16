using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class PortableAutonomousCompilationTests
{
    [Fact]
    public async Task SourceTemplateReplaysInheritanceAfterOriginalXmlIsRemoved()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string baseXml = """
                <SCCollection>
                  <SCType ID="ShopBase" Type="AbstractMachine">
                    <ShopProperty Type="String" DefaultValue="User data" Caption="Custom property"/>
                    <SCArray ID="Items"><SCType ID="First" Type="String" DefaultValue="Old item"/></SCArray>
                  </SCType>
                </SCCollection>
                """;
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(baseXml);
            string file = Path.Combine(directory, "base.xml");
            await File.WriteAllBytesAsync(file, bytes);
            var declarations = JsonSerializer.SerializeToElement(new
            {
                schema = "mm.template-declarations/1", entry = "ShopMill", root = directory,
                sources = new object[]
                {
                    new { path = "base.xml", sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) },
                    new { xml = """
                        <SCCollection>
                          <SCType ID="ShopMill" Type="ShopBase">
                            <ShopProperty Comment="Inherited content"/>
                            <SCArray ID="Items"/>
                          </SCType>
                        </SCCollection>
                        """ }
                }
            });
            using var compiled = JsonDocument.Parse(await OsdTools.CompileTemplateDeclarations(declarations));
            File.Delete(file);
            var portable = compiled.RootElement.GetProperty("sourceTemplate").GetProperty("declarations");
            Assert.False(portable.TryGetProperty("root", out _));
            var replay = await KinematicStandard.ExpandDeclarations(portable, default);
            var machine = replay.Root!.Element("SCType")!;
            Assert.Equal("User data", (string?)machine.Element("ShopProperty")!.Attribute("DefaultValue"));
            Assert.Equal("Custom property", (string?)machine.Element("ShopProperty")!.Attribute("Caption"));
            Assert.Equal("Inherited content", (string?)machine.Element("ShopProperty")!.Attribute("Comment"));
            Assert.Empty(machine.Element("SCArray")!.Elements());
            Assert.Equal(compiled.RootElement.GetProperty("xml").GetString(), replay.ToString(SaveOptions.DisableFormatting));
        }
        finally
        {
            File.Delete(Path.Combine(directory, "base.xml"));
            Directory.Delete(directory);
        }
    }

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
