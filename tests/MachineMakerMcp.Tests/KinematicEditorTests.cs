using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicEditorTests
{
    [SwissNativeFact]
    public Task ReopensEditsAndSavesNewMachine() => SwissNativeServer.Run(async call =>
    {
        var request = JsonNode.Parse("""
          {"definition":{"name":"Проверка X","nodes":[
            {"id":"Base","kind":"base"},
            {"id":"AxisX","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X","min":-50,"max":100},
            {"id":"Head","kind":"tool","parent":"AxisX","number":1},
            {"id":"Table","kind":"workpiece","parent":"Base","number":1}
          ]},"editorReady":true}
          """)!;
        var result = await call("create_kinematic_draft", request);
        Assert.True(result["machineCoreVerified"]!.GetValue<bool>());
        Assert.False(result["editorVerified"]!.GetValue<bool>());
        Assert.True(result["editorRoundTrip"]!["contentHashVerified"]!.GetValue<bool>());
        var xml = XDocument.Load(result["path"]!.GetValue<string>());
        Assert.Equal("Проверка X", (string?)xml.Root!.Element("SCType")!.Attribute("Caption"));
        Assert.Equal("X", (string?)Assert.Single(xml.Descendants("Address")).Attribute("DefaultValue"));
        Assert.Single(xml.Descendants("SCType"), x => (string?)x.Attribute("ID") == "SchemeContentHash");
    });
}
