using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class KinematicTemplateSettingsTests
{
    [Fact]
    public async Task TemplateCopiesTypedSettingsAndRejectsADanglingSubmachineReference()
    {
        var folder = Directory.CreateTempSubdirectory("mm-template-settings-");
        string path = Path.Combine(folder.FullName, "sample.xml");
        string? output = null;
        try
        {
            await File.WriteAllTextAsync(path, """
                <SCCollection>
                  <SCType ID="Sample" Type="AbstractMillMachine" Enabled="True">
                    <Name DefaultValue="Sample"/><GUID DefaultValue="old"/>
                    <MachineDimensions><Geometry><Width DefaultValue="10"/><Depth DefaultValue="20"/></Geometry></MachineDimensions>
                    <Schema>
                      <SCType ID="AxisA" Type="TMachineAxis"><AxisType DefaultValue="Rotary"/></SCType>
                      <SCType ID="Holder" Type="TLatheCutterHolder"><ToolNumber DefaultValue="1"/></SCType>
                    </Schema>
                    <MachineStateParameters>
                      <SCType ID="AxisAPos" Type="TMachineStateParameter"><Address DefaultValue="A"/></SCType>
                    </MachineStateParameters>
                    <SubMachinesList><SCType ID="Setup" Type="SubMachine5x"><R1AxisID DefaultValue=""/></SCType></SubMachinesList>
                  </SCType>
                </SCCollection>
                """);
            string sha256 = OsdTools.Hash(File.ReadAllBytes(path));
            JsonElement Definition(string r1Axis) => JsonSerializer.SerializeToElement(new
            {
                name = "New", template = new { path, sha256 }, images = new { },
                machineDimensions = new { Geometry = new { Width = 12.5 } },
                axes = new[] { new { id = "AxisAPos", control = "CNC", increment = 0.1, hasBrake = true, priority = -1, order = 2 } },
                holders = new[] { new { id = "Holder", number = 7, channel = 1 } },
                submachines = new[] { new { id = "Setup", caption = "First setup", r1Axis } }
            });
            var result = JsonSerializer.Deserialize<JsonElement>(await OsdTools.CreateKinematicDraft(Definition("AxisA")));
            output = result.GetProperty("folder").GetString();
            var doc = XDocument.Load(result.GetProperty("path").GetString()!);
            string? Value(string node) => (string?)doc.Descendants(node).Single().Attribute("DefaultValue");
            Assert.Equal("12.5", Value("Width"));
            Assert.Equal("20", Value("Depth"));
            Assert.Equal("Continues", Value("AxisControl"));
            Assert.Equal("0.1", Value("Incr"));
            Assert.Equal("True", Value("HasBrake"));
            Assert.Equal("-1", Value("Priority"));
            Assert.Equal("2", Value("Order"));
            Assert.Equal("7", Value("ToolNumber"));
            Assert.Equal("1", Value("Channel"));
            Assert.Equal("AxisA", Value("R1AxisID"));
            Assert.Equal("First setup", (string?)doc.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == "Setup").Attribute("Caption"));
            var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.CreateKinematicDraft(Definition("Holder")));
            Assert.Contains("KINEMATIC_TEMPLATE_NODE_REFERENCE", error.Message);
            Assert.Equal(sha256, OsdTools.Hash(File.ReadAllBytes(path)));
        }
        finally
        {
            folder.Delete(true);
            if (output != null) Directory.Delete(output, true);
        }
    }
}
