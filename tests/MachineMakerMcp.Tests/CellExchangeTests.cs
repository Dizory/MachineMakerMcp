using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class CellExchangeTests
{
    [Fact]
    public async Task ExchangesHeadAndGripperThroughAMatchedInterfaceInSavedXml()
    {
        static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
        object Device(string name, string group) => new
        {
            @namespace = name, addresses = new { },
            definition = new
            {
                name, group,
                nodes = new object[] { new { id = "Base", kind = "base" },
                    new { id = "End", kind = "tool", parent = "Base", number = 1 },
                    new { id = "Part", kind = "workpiece", parent = "Base", number = 1 } }
            },
            connectors = new[] { new { id = "Inlet", node = "Base", kind = "Flange", role = "in", interfaceId = "P63" } },
            connection = new { host = "arm:Dock", mount = "Inlet" }
        };
        var modules = JsonSerializer.SerializeToElement(new object[]
        {
            Device("head", "Milling"), Device("grip", "Robot"),
            Json("""
                {"namespace":"arm","addresses":{"A":"A1"},"definition":{"name":"Arm","group":"Robot","nodes":[
                 {"id":"Base","kind":"base"},{"id":"Wrist","kind":"rotary","address":"A","direction":[0,0,1],
                  "parent":"Base","min":-90,"max":90}]},
                 "connectors":[{"id":"Dock","node":"Wrist","kind":"Flange","role":"out","interfaceId":"P63","activeModule":"head"}]}
                """)
        });
        var saved = Json(await OsdTools.SaveKinematicCell("Cell", "Robot", modules, xmlOnly: true));
        try
        {
            var opened = Json(await OsdTools.OpenKinematicCell(saved.GetProperty("path").GetString()!,
                saved.GetProperty("sourceSha256").GetString()!, equipmentSelections:
                    Json("""[{"port":"arm:Dock","activeModule":"grip"}]""")));
            var tree = KinematicTree.ForPreview(opened.GetProperty("draftArguments").GetProperty("definition"));
            Assert.True(tree.Equipment.IsInactive("head_End"));
            Assert.False(tree.Equipment.IsInactive("grip_End"));
            Assert.True(opened.GetProperty("savedXmlVerified").GetBoolean());
            var excluded = Assert.Throws<McpException>(() => OsdTools.AssembleKinematicCell("Cell", "Robot", modules,
                Json("""[{"kind":"setup","submachine":{"id":"Invalid","toolNode":"head:End","workpieceNode":"grip:Part"}}]""")));
            Assert.Contains("mutually exclusive equipment branches", excluded.Message);

            var standbyAxis = JsonNode.Parse(modules.GetRawText())!;
            standbyAxis[1]!["addresses"]!["X"] = "Gx";
            standbyAxis[1]!["definition"]!["nodes"]!.AsArray().Add(JsonNode.Parse("""
                {"id":"Slide","kind":"linear","parent":"Base","address":"X","direction":[1,0,0],"min":-10,"max":10}
                """));
            standbyAxis[2]!["definition"]!["nodes"]!.AsArray().Add(JsonNode.Parse("""
                {"id":"AuxTool","kind":"tool","parent":"Base","number":2}
                """));
            var inactiveDrive = Assert.Throws<McpException>(() => OsdTools.AssembleKinematicCell("Cell", "Robot",
                Json(standbyAxis.ToJsonString()),
                Json("""[{"kind":"toolFeed","tool":"arm:AuxTool","axis":"grip:Slide","coordinate":"X"}]""")));
            Assert.Contains("depends on inactive equipment node", inactiveDrive.Message);

            var invalid = JsonNode.Parse(modules.GetRawText())!;
            invalid[0]!["connectors"]![0]!["interfaceId"] = "P64";
            Assert.Throws<McpException>(() => OsdTools.AssembleKinematicCell("Cell", "Robot", Json(invalid.ToJsonString())));
        }
        finally { Directory.Delete(saved.GetProperty("folder").GetString()!, true); }
    }
}
