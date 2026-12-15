using System.Text.Json.Nodes;
using System.Xml.Linq;
using System.Security.Cryptography;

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

    [SwissNativeFact]
    public Task ImportsTemplateAndWritesFreshEditorMetadata() => SwissNativeServer.Run(async call =>
    {
        var source = await call("create_kinematic_draft", JsonNode.Parse("""
            {"definition":{"name":"Template","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"AxisX","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X","min":-50,"max":100},
              {"id":"Head","kind":"tool","parent":"AxisX","number":1},
              {"id":"Table","kind":"workpiece","parent":"Base","number":1}
            ]}}
            """)!);
        string path = source["path"]!.GetValue<string>();
        var template = XDocument.Load(path);
        var machine = template.Root!.Element("SCType")!;
        machine.Add(new XElement("SCType", new XAttribute("ID", "MachineMakerVersion"),
            new XAttribute("Type", "String"), new XAttribute("DefaultValue", "0.0.0.0")));
        template.Root.Add(new XElement("SCType", new XAttribute("ID", "SchemeContentHash"),
            new XAttribute("Type", "String"), new XAttribute("DefaultValue", "obsolete")));
        template.Save(path);
        var result = await call("create_kinematic_draft", new JsonObject
        {
            ["editorReady"] = true,
            ["definition"] = new JsonObject
            {
                ["name"] = "Restored template",
                ["template"] = new JsonObject
                {
                    ["path"] = path,
                    ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))
                },
                ["images"] = new JsonObject(),
                ["axes"] = JsonNode.Parse("""[{"id":"AxisXPos","min":-25}]""")
            }
        });
        Assert.True(result["machineCoreVerified"]!.GetValue<bool>());
        var saved = XDocument.Load(result["path"]!.GetValue<string>());
        var savedMachine = saved.Root!.Element("SCType")!;
        Assert.Equal("Restored template", (string?)savedMachine.Attribute("Caption"));
        Assert.Equal("-25", (string?)Assert.Single(savedMachine.Descendants("Min")).Attribute("DefaultValue"));
        Assert.NotEqual("0.0.0.0", (string?)Assert.Single(savedMachine.Elements("SCType"),
            e => (string?)e.Attribute("ID") == "MachineMakerVersion").Attribute("DefaultValue"));
        Assert.NotEqual("obsolete", (string?)Assert.Single(saved.Root.Elements("SCType"),
            e => (string?)e.Attribute("ID") == "SchemeContentHash").Attribute("DefaultValue"));
    });
}
