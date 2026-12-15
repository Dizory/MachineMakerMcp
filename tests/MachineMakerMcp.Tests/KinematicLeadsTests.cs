using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicLeadsTests
{
    [Fact]
    public void NamedCommandsKeepRuleIdsAndOtherDirectionOnEdit()
    {
        var definition = JsonSerializer.SerializeToElement(new
        {
            name = "Cell", group = "Robot", nodes = new[] { new { id = "Base", kind = "base" } },
            leads = new { approach = new[] { new { name = "Start", avoidCollisions = true } },
                retract = new[] { new { name = "Back", command = "Z0" } }, heavyAxes = "E1; E2" }
        });
        var machine = KinematicXml.Build(KinematicTree.Parse(definition), definition, "Cell", Guid.Empty)
            .Root!.Element("SCType")!;
        var leads = machine.Element("Leads")!;
        var approach = leads.Element("ApproachCommands")!.Element("SCArray")!;
        var id = approach.Element("Rule")!.Element("RuleID")!.Value;
        Assert.True(Guid.TryParse(id, out _));
        Assert.Equal("Auto", approach.Element("Rule")!.Element("Command")!.Value);
        Assert.Equal("E1; E2", (string?)leads.Descendants("HeavyAxes").Single().Attribute("DefaultValue"));
        KinematicLeads.Apply(machine, JsonSerializer.SerializeToElement(new
            { approach = new[] { new { name = "Start", command = "Z1" } } }));
        Assert.Equal(id, approach.Element("Rule")!.Element("RuleID")!.Value);
        Assert.Equal("Z1", approach.Element("Rule")!.Element("Command")!.Value);
        Assert.Equal("Z0", leads.Element("ReturnCommands")!.Descendants("Command").Single().Value);
        Assert.Throws<McpException>(() => KinematicLeads.Apply(machine, JsonSerializer.SerializeToElement(new
            { retract = new[] { new { name = "Back", avoidCollisions = true, command = "Z2" } } })));
    }
}
