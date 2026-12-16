using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicAutoSetupTests
{
    [Fact]
    public void IdentifiesNonstandardAddressesAndAppliesOnlySelectedSign()
    {
        var definition = Json("""
            {"name":"Mill","nodes":[
            {"id":"Base","kind":"base"},
            {"id":"Cross","parent":"Base","kind":"linear","address":"U","direction":[1,0,0],"min":-10,"max":10},
            {"id":"Long","parent":"Cross","kind":"linear","address":"V","direction":[0,1,0],"min":-10,"max":10,"scale":2},
            {"id":"Ram","parent":"Long","kind":"linear","address":"W","direction":[0,0,1],"min":-10,"max":10,"scale":-3},
            {"id":"Head","parent":"Ram","kind":"tool","number":1},
            {"id":"Table","parent":"Base","kind":"workpiece","number":1}]}
            """);
        var result = Json(OsdTools.AutoSetupKinematics(definition));
        Assert.Equal("Cross", result.GetProperty("axes").GetProperty("X").GetString());
        Assert.Equal("Long:scale", result.GetProperty("fixes")[0].GetProperty("id").GetString());
        Assert.Equal("Ram:scale", result.GetProperty("fixes")[1].GetProperty("id").GetString());
        Assert.Throws<McpException>(() => KinematicTree.Parse(definition));
        Assert.Equal(JsonValueKind.Null, result.GetProperty("definition").ValueKind);
        Assert.Throws<McpException>(() => OsdTools.AutoSetupKinematics(definition, fixIds: ["Cross:scale"]));
        var applied = Json(OsdTools.AutoSetupKinematics(definition, fixIds: ["Ram:scale"])).GetProperty("definition");
        Assert.Equal(-3, definition.GetProperty("nodes")[3].GetProperty("scale").GetInt32());
        Assert.Equal(1, applied.GetProperty("nodes")[3].GetProperty("scale").GetInt32());
        Assert.Equal(2, applied.GetProperty("nodes")[2].GetProperty("scale").GetInt32());
        var normalized = Json(OsdTools.AutoSetupKinematics(applied, fixIds: ["Long:scale"])).GetProperty("definition");
        Assert.Equal(1, normalized.GetProperty("nodes")[2].GetProperty("scale").GetInt32());
        Assert.Equal("pass", Json(OsdTools.AutoSetupKinematics(normalized)).GetProperty("validation").GetProperty("status").GetString());
    }

    [Fact]
    public void FlagProtectsManualRulesAndMillingDefaultsFollowRotaryAddresses()
    {
        var machine = XElement.Parse("""
            <SCCollection><SCType ID="Mill"><Group DefaultValue="Milling" />
            <MachineStateParameters><A0><Group DefaultValue="RotaryAxis" /><Address DefaultValue="A" /></A0>
            </MachineStateParameters></SCType></SCCollection>
            """).Element("SCType")!;
        var defaults = Json("""{"generateDefaults":true}""");
        KinematicLeads.Apply(machine, defaults);
        Assert.Equal("A; SLCS(X Y; Z)", Command("ApproachCommands"));
        KinematicLeads.Apply(machine, Json("""{"approach":[{"name":"Custom","command":"Z5"}]}"""));
        Assert.Contains("LeadsEditedManually", machine.Parent!.ToString());
        KinematicLeads.Apply(machine, defaults);
        Assert.Equal("Z5", Command("ApproachCommands"));
        Assert.Equal("SLCS(Z; X Y); A", Command("ReturnCommands"));

        string Command(string list) => machine.Element("Leads")!.Element(list)!.Descendants("Command").Single().Value;
    }

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
