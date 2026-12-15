using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicInheritedTests
{
    [Fact]
    public void RobotLayersKeepAxisTypeAndOverrideOnlyNamedFields()
    {
        var parent = XElement.Parse("""
            <SCCollection><SCType ID="AbstractArticulatedRobot" Type="AbstractMachine">
              <Group DefaultValue="Robot"/>
              <MachineStateParameters><SCType ID="AxisA1Pos" Type="TMachineStateParameter">
                <Address DefaultValue="A1"/><Min DefaultValue="-20"/><Max DefaultValue="45"/>
              </SCType></MachineStateParameters><Schema/>
            </SCType></SCCollection>
            """).Element("SCType")!;
        var child = XElement.Parse("""
            <SCType ID="FanucRobotTemplate" Type="AbstractArticulatedRobot">
              <MachineStateParameters><AxisA1Pos><Min DefaultValue="-5"/></AxisA1Pos></MachineStateParameters>
              <Schema><SCType ID="Arm" Type="TMachineAxis">
                <ParameterName DefaultValue="AxisA1Pos"/><AxisType DefaultValue="Rotary"/>
                <ImageFile DefaultValue="private.osd" Enabled="True"/>
              </SCType></Schema>
            </SCType>
            """);
        var stock = KinematicStandard.ComposeRobot(parent, child);
        var local = XDocument.Parse("""
            <SCCollection><SCType ID="Local" Type="FanucRobotTemplate" Enabled="True" Caption="Trial">
              <MachineStateParameters><AxisA1Pos><Max DefaultValue="80"/></AxisA1Pos></MachineStateParameters>
              <Schema><Arm Caption="Rotating arm"/></Schema>
            </SCType></SCCollection>
            """);
        var layer = local.Root!.Element("SCType")!;
        var machine = KinematicStandard.MergeInherited(stock, local, layer).Root!.Element("SCType")!;
        var axis = machine.Element("MachineStateParameters")!.Elements().Single();
        Assert.Equal("AbstractMachine", (string?)machine.Attribute("Type"));
        Assert.Equal("TMachineStateParameter", (string?)axis.Attribute("Type"));
        Assert.Equal("-5", (string?)axis.Element("Min")!.Attribute("DefaultValue"));
        Assert.Equal("80", (string?)axis.Element("Max")!.Attribute("DefaultValue"));
        var arm = machine.Element("Schema")!.Elements().Single();
        Assert.Equal("Rotating arm", (string?)arm.Attribute("Caption"));
        Assert.Equal("TMachineAxis", (string?)arm.Attribute("Type"));
        Assert.Empty(machine.Descendants("ImageFile"));
        Assert.Equal("-20", (string?)parent.Descendants("Min").Single().Attribute("DefaultValue"));
        layer.Element("Schema")!.Add(new XElement("Arm"));
        Assert.Throws<McpException>(() => KinematicStandard.MergeInherited(stock, local, layer));
    }

    [Fact]
    public async Task EditApplicationsAndUnlinkVisibilityWithoutRetiringTheHolder()
    {
        var input = JsonSerializer.SerializeToElement(new
        {
            name = "Fixture", nodes = new object[]
            {
                new { id = "Base", kind = "base" },
                new { id = "Shield", parent = "Base", kind = "fixed", visibleWithTool = "Jaw" },
                new { id = "Jaw", parent = "Base", kind = "tool", number = 1, applications = new[] { "Gripper", "Welder" } }
            }
        });
        var draft = JsonNode.Parse(await OsdTools.CreateKinematicDraft(input))!;
        var inspection = JsonNode.Parse(await OsdTools.InspectKinematicTemplate((string)draft["path"]!))!;
        JsonNode Node(string id) => inspection["nodes"]!.AsArray().Single(n => (string?)n!["id"] == id)!;
        Assert.Equal("Jaw", (string?)Node("Shield")["visibleWithTool"]);
        Assert.Equal(2, Node("Jaw")["applications"]!.AsArray().Count);
        var template = inspection["template"]!;
        var remove = JsonSerializer.SerializeToElement(new { name = "Bad", template, images = new {},
            edits = new[] { new { op = "remove", id = "Jaw" } } });
        var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.CreateKinematicDraft(remove));
        Assert.Contains("KINEMATIC_VISIBILITY", error.Message);
        var edit = JsonSerializer.SerializeToElement(new { name = "New", template, images = new {},
            holders = new[] { new { id = "Jaw", applications = new[] { "HeatTreatment" } } },
            edits = new[] { new { op = "visibility", id = "Shield", holder = (string?)null } } });
        var edited = JsonNode.Parse(await OsdTools.CreateKinematicDraft(edit))!;
        inspection = JsonNode.Parse(await OsdTools.InspectKinematicTemplate((string)edited["path"]!))!;
        Assert.Null(Node("Shield")["visibleWithTool"]);
        Assert.Equal("HeatTreatment", (string?)Assert.Single(Node("Jaw")["applications"]!.AsArray()));
    }
}
