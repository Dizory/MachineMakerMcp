using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicAutonomousDeclarationTests
{
    [Fact]
    public async Task ResolvesPinnedAndInlineDeclarationsAndPreviewsExplicitMachine()
    {
        var folder = Directory.CreateTempSubdirectory("mm-declarations-");
        try
        {
            const string baseline = """
                <SCCollection>
                  <SCType ID="ShopDouble" Type="Double" DimensionKind="Linear" DefaultValue="12"/>
                  <SCType ID="ShopSpecialDouble" Type="ShopDouble" InchDefaultValue="0.5"/>
                  <SCType ID="ShopBase" Type="AbstractMachine" Enabled="True">
                    <GUID/><Name/><Group DefaultValue="Generic"/><MachineStateParameters/>
                    <Schema Type="TMachineNode"/>
                    <Tuning Type="ComplexType" CustomAttribute="keep">
                      <ShopTravel Type="ShopSpecialDouble"/>
                      <Uncharted Token="original"><Payload>shop text</Payload></Uncharted>
                    </Tuning>
                  </SCType>
                </SCCollection>
                """;
            const string variant = """
                <SCCollection>
                  <SCType ID="ShopIntermediate" Type="ShopBase">
                    <Tuning><ShopTravel DefaultValue="23"/></Tuning>
                  </SCType>
                  <SCType ID="ShopFinal" Type="ShopIntermediate">
                    <Tuning><ShopTravel Type="ShopSpecialDouble" Caption="Travel"/></Tuning>
                  </SCType>
                </SCCollection>
                """;
            var files = folder.CreateSubdirectory("types");
            byte[] data = Encoding.UTF8.GetBytes(baseline);
            await File.WriteAllBytesAsync(Path.Combine(files.FullName, "base.xml"), data);
            var declarations = new
            {
                schema = KinematicStandard.DeclarationSchema, root = folder.FullName, entry = "ShopFinal",
                sources = new object[] { new { path = "types/base.xml", sha256 = OsdTools.Hash(data) }, new { xml = variant } }
            };
            var inspection = JsonNode.Parse(await OsdTools.InspectTemplateDeclarations(JsonSerializer.SerializeToElement(declarations)))!;
            var xml = XDocument.Parse(inspection["xml"]!.GetValue<string>());
            var machine = xml.Root!.Element("SCType")!;
            var tuning = machine.Element("Tuning")!;
            Assert.Equal("keep", (string?)tuning.Attribute("CustomAttribute"));
            Assert.Equal("shop text", tuning.Element("Uncharted")!.Element("Payload")!.Value);
            var travel = tuning.Element("ShopTravel")!;
            Assert.Equal("23", (string?)travel.Attribute("DefaultValue"));
            Assert.Equal("0.5", (string?)travel.Attribute("InchDefaultValue"));
            Assert.Equal("Double", (string?)travel.Attribute("Type"));
            Assert.Equal("Tuning.ShopTravel", Assert.Single(inspection["properties"]!.AsArray())!["path"]!.GetValue<string>());

            var definition = JsonSerializer.SerializeToElement(new
            {
                name = "PortableShop", template = inspection["template"], images = new { },
                properties = new[] { new { path = "Tuning.ShopTravel", value = 27.5 } }
            });
            Assert.NotNull(JsonNode.Parse(await OsdTools.PreviewKinematicTemplate(definition)));
            var result = JsonNode.Parse(await OsdTools.CreateKinematicDraft(definition))!;
            var written = XDocument.Load(result["path"]!.GetValue<string>());
            Assert.Equal("27.5", (string?)written.Descendants("ShopTravel").Single().Attribute("DefaultValue"));
            Assert.Equal("shop text", written.Descendants("Payload").Single().Value);
            await File.WriteAllTextAsync(Path.Combine(files.FullName, "base.xml"), baseline + " ");
            var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.InspectTemplateDeclarations(
                JsonSerializer.SerializeToElement(declarations)));
            Assert.Contains("SHA-256 mismatch", error.Message);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task ReappliesSubtypeDefaultsWhenOverrideReturnsToOriginalSubtype()
    {
        const string xml = """
            <SCCollection>
              <SCType ID="ShopA" Type="Double" DefaultValue="1"/>
              <SCType ID="ShopB" Type="Double" DefaultValue="2"/>
              <SCType ID="ShopBase" Type="AbstractMachine">
                <Travel Type="ShopA"/>
              </SCType>
              <SCType ID="ShopIntermediate" Type="ShopBase">
                <Travel Type="ShopB"/>
              </SCType>
              <SCType ID="ShopFinal" Type="ShopIntermediate">
                <Travel Type="ShopA"/>
              </SCType>
            </SCCollection>
            """;
        var declarations = JsonSerializer.SerializeToElement(new
        {
            schema = KinematicStandard.DeclarationSchema, entry = "ShopFinal", sources = new[] { new { xml } }
        });

        var result = await KinematicStandard.ExpandDeclarations(declarations, default);

        var travel = Assert.Single(result.Descendants("Travel"));
        Assert.Equal("1", (string?)travel.Attribute("DefaultValue"));
        Assert.Equal("Double", (string?)travel.Attribute("Type"));
    }

}
