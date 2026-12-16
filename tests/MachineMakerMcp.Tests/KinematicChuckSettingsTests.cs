using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicChuckSettingsTests
{
    [Fact]
    public async Task PersistsPlaneOnMountedChuckAndUsesItDuringValidation()
    {
        var definition = JsonNode.Parse("""
            {"name":"LatheSettings","group":"MillTurn","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Spindle","kind":"fixed","parent":"Base"},
              {"id":"Seat","kind":"fixed","parent":"Spindle"},
              {"id":"ChuckEquipment","kind":"fixed","parent":"Seat"},
              {"id":"ChuckFace","kind":"workpiece","parent":"ChuckEquipment","number":1},
              {"id":"X","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X","min":-100,"max":100},
              {"id":"Z","kind":"linear","parent":"X","direction":[0,0,1],"address":"Z","min":-100,"max":100},
              {"id":"Tool","kind":"tool","parent":"Z","number":1}],
             "equipment":[{"connector":"Seat","selector":"ChuckSelect","activeNode":"ChuckEquipment","emptyNode":"BareSeat","branches":["ChuckEquipment"]}],
             "latheConnectors":[{"id":"Seat","owner":"Spindle","kind":"mainChuck","selector":"ChuckSelect"}],
             "machineSettings":{"chucks":[{"mechanism":"ChuckEquipment","lathePlane":"PlaneXY"}]}}
            """)!;
        var input = JsonSerializer.SerializeToElement(definition);
        var validation = Parse(OsdTools.ValidateLatheKinematics(input, "ChuckFace", frameConvention: "mm19Chuck"));
        Assert.Equal("mechanism", validation.GetProperty("planeSource").GetString());
        Assert.Equal("Y", validation.GetProperty("normalCoordinate").GetString());
        var overridden = Parse(OsdTools.ValidateLatheKinematics(input, "ChuckFace", lathePlane: "PlaneXZ"));
        Assert.Equal("argument", overridden.GetProperty("planeSource").GetString());

        var draft = Parse(await OsdTools.CreateKinematicDraft(input, editorReady: true));
        string path = draft.GetProperty("path").GetString()!;
        string sha = draft.GetProperty("sourceSha256").GetString()!;
        var inspected = Parse(await OsdTools.InspectKinematicTemplate(path, sha));
        var settings = inspected.GetProperty("machineSettings").GetProperty("chucks")[0];
        Assert.Equal("Schema/Spindle/Seat/ChuckSelect/ChuckEquipment", settings.GetProperty("mechanism").GetString());

        var reopened = JsonNode.Parse(await OsdTools.ReopenKinematicDraft(path, sha))!["draftArguments"]!["definition"]!;
        reopened["machineSettings"] = JsonNode.Parse("{\"chucks\":[" + settings.GetRawText() + "]}");
        reopened["machineSettings"]!["chucks"]![0]!["lathePlane"] = "PlaneXZ";
        var edited = Parse(await OsdTools.CreateKinematicDraft(JsonSerializer.SerializeToElement(reopened), editorReady: true));
        var plane = XDocument.Load(edited.GetProperty("path").GetString()!).Descendants("SCType")
            .Single(e => (string?)e.Attribute("ID") == "LathePlane");
        Assert.Equal("PlaneXZ", (string?)plane.Attribute("DefaultValue"));
        Assert.Equal("MechanismParameters", (string?)plane.Parent!.Attribute("ID"));
        Assert.Equal("ChuckEquipment", (string?)plane.Parent.Parent!.Attribute("ID"));

        definition["machineSettings"]!["chucks"]![0]!["mechanism"] = "Seat";
        await Assert.ThrowsAsync<McpException>(() => OsdTools.CreateKinematicDraft(JsonSerializer.SerializeToElement(definition)));
    }

    [Fact]
    public void RobotSettingsRoundTripThroughTheNativeControlData()
    {
        var machine = new XElement("SCType", new XElement("Group", new XAttribute("DefaultValue", "Robot")));
        var settings = Parse("""
            {"robot":{"redundantAxis":"KukaLBRiiwa","swapToolAndWorkpieceFrames":true}}
            """);
        KinematicMachineSettings.Apply(machine, settings);
        Assert.True(JsonElement.DeepEquals(settings, JsonSerializer.SerializeToElement(KinematicMachineSettings.Describe(machine))));
        Assert.Equal("True", (string?)machine.Element("ControlData")!.Element("ToolFrameOutput")!
            .Element("SwapToolAndWorkpieceFrames")!.Attribute("DefaultValue"));
        KinematicMachineSettings.Apply(machine, Parse("""{"robot":{"redundantAxis":"None"}}"""));
        Assert.Equal("None", (string?)machine.Descendants("RedundantAxis").Single().Attribute("DefaultValue"));
    }

    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);
}
