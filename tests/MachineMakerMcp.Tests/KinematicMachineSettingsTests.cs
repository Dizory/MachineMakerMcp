using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicMachineSettingsTests
{
    [Fact]
    public void RobotWcsBindsToLinearBaseAndFileReferencesStayPortable()
    {
        var machine = XElement.Parse("""
            <SCType ID="Cell" Type="AbstractMachine"><Group DefaultValue="Robot"/>
            <Schema><SCType ID="Rail" Type="TMachineAxis"><AxisType DefaultValue="Linear"/>
            <SCType ID="J1" Type="TMachineAxis"><AxisType DefaultValue="Rotary"/></SCType></SCType></Schema>
            </SCType>
            """);
        KinematicMachineSettings.Apply(machine, JsonSerializer.SerializeToElement(new
        {
            robot = new { wcsAxis = "Rail" },
            files = new { postprocessor = "$(PROGRAM_PERSONAL)/Postprocessors/Cell.sppx", interpreter = "Cell.snci" }
        }));
        var description = JsonSerializer.SerializeToElement(KinematicMachineSettings.Describe(machine));
        Assert.True(description.GetProperty("robot").GetProperty("moveWcsWithBase").GetBoolean());
        Assert.Equal("Rail", description.GetProperty("robot").GetProperty("wcsAxis").GetString());
        Assert.Equal(@"$(PROGRAM_PERSONAL)\Postprocessors\Cell.sppx",
            description.GetProperty("files").GetProperty("postprocessor").GetString());
        Assert.Equal("Cell.snci", (string?)machine.Element("SNCIFile")?.Attribute("DefaultValue"));
        foreach (var invalid in new object[] {
            new {robot = new {wcsAxis="J1"}}, new {robot = new {wcsAxis="NoSuchRail"}},
            new {files = new {postprocessor="../other.sppx"}}, new {files = new {interpreter=@"\\host\share\x.snci"}}
        }) Assert.Throws<McpException>(() => KinematicMachineSettings.Apply(new XElement(machine),
            JsonSerializer.SerializeToElement(invalid)));
        KinematicMachineSettings.Apply(machine, JsonSerializer.SerializeToElement(new {robot = new {moveWcsWithBase=false}}));
        Assert.Empty(machine.Descendants("RobotBaseAxisID"));
    }

    [Fact]
    public async Task RoundTripsMachineOptionsAndEditsOneTubeWithoutChangingInterpolation()
    {
        JsonElement definition = JsonSerializer.Deserialize<JsonElement>("""
        {"name":"Settings", "group":"MillTurn", "nodes":[
          {"id":"Base","kind":"base"},
          {"id":"AxisX","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X","min":-100,"max":100},
          {"id":"Head","kind":"tool","parent":"AxisX","number":1},
          {"id":"Chuck","kind":"workpiece","parent":"Base","number":1}],
        "machineSettings":{
          "assembly":{"developer":"MCP","priority":900,"reordering":"ToolChanges"},
          "toolFrame":{"format":"Quaternion","machineStateFlags":true,"contactNormal":false},
          "radiusCompensation":{"normalApproach":true,"sharpCornerDeg":135},
          "arcs":{"xy":true,"zx":true,"division":"Quadrants","minLengthMm":0.1,"maxRadiusMm":250,"reorientation":"rmBaseCS"},
          "interpolation":{"polar":true,"cncPolar":true,"cylindrical":true,"cncCylindrical":false,"startFromC0":true},
          "tcpm":{"available":true,"defaultOn":false,"workpieceZero":true},
          "indexed5Axis":{"toolTip":true,"coordinateAxes":false},
          "origins":{"first":54,"step":1,"prefix":"G"},
          "localCS":{"positioning":"Turn","sequence":"ZYX","degrees":true},
          "simulation":{"toolChange":true,"revolutionBodies":false,"gougeToleranceMm":0.04,"method":"smSolid",
              "resolution":"srHigh","checkSpindleDirection":true,"activePartOnly":false},
          "coolants":[{"number":1,"supported":true,"name":"Water","switchTime":0.5},{"number":20,"supported":false}]
        }}
        """);
        var first = JsonSerializer.Deserialize<JsonElement>(await OsdTools.CreateKinematicDraft(definition, editorReady:true));
        var path = first.GetProperty("path").GetString()!;
        string sha = first.GetProperty("sourceSha256").GetString()!;
        var report = JsonSerializer.Deserialize<JsonElement>(await OsdTools.InspectKinematicTemplate(path,sha));
        Assert.True(JsonElement.DeepEquals(definition.GetProperty("machineSettings"), report.GetProperty("machineSettings")));
        var xml = XDocument.Load(path);
        Assert.Equal("True", (string?)xml.Descendants("RotaryTrans").Single().Element("OldPPCompatibility")!.Attribute("DefaultValue"));
        var reopen = JsonNode.Parse(await OsdTools.ReopenKinematicDraft(path,sha))!;
        var edits = reopen["draftArguments"]!["definition"]!;
        edits["machineSettings"] = JsonNode.Parse("""{"coolants":[{"number":1,"switchTime":1.5}]}""");
        var next = JsonSerializer.Deserialize<JsonElement>(await OsdTools.CreateKinematicDraft(
            JsonSerializer.SerializeToElement(edits), editorReady: true));
        var saved = XDocument.Load(next.GetProperty("path").GetString()!);
        Assert.Equal("1.5", (string?)saved.Descendants("SwitchTime").Single().Attribute("DefaultValue"));
        Assert.Equal("Water", (string?)saved.Descendants("TubeName").Single().Attribute("DefaultValue"));
        Assert.True(XNode.DeepEquals(xml.Descendants("ControlData").Single(),saved.Descendants("ControlData").Single()));
        Assert.True(XNode.DeepEquals(xml.Descendants("Simulation").Single(),saved.Descendants("Simulation").Single()));
        Assert.Equal("srHigh", (string?)saved.Descendants("Simulation_Resolution").Single().Attribute("DefaultValue"));
        edits["machineSettings"] = JsonNode.Parse("""{"radiusCompensation":{"sharpCornerDeg":181}}""");
        await Assert.ThrowsAsync<McpException>(() => OsdTools.CreateKinematicDraft(JsonSerializer.SerializeToElement(edits)));
        edits["machineSettings"] = JsonNode.Parse("""{"arcs":{"maxRadiusMm":0}}""");
        await Assert.ThrowsAsync<McpException>(() => OsdTools.CreateKinematicDraft(JsonSerializer.SerializeToElement(edits)));
    }
}
