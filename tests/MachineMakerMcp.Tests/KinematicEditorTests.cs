using System.Text.Json.Nodes;
using System.Xml.Linq;
using System.Security.Cryptography;

namespace MachineMakerMcp.Tests;

public sealed class KinematicEditorTests
{
    [Fact]
    public Task RoundTripsStandaloneDraftXml() => SwissNativeServer.Run(async call =>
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
        Assert.False(result["machineCoreVerified"]!.GetValue<bool>());
        Assert.False(result["editorVerified"]!.GetValue<bool>());
        Assert.True(result["editorRoundTrip"]!["contentHashVerified"]!.GetValue<bool>());
        Assert.Equal("standaloneXml", (string?)result["editorRoundTrip"]!["scope"]);
        Assert.Equal(5, (int)result["editorRoundTrip"]!["restoredNodes"]!);
        var xml = XDocument.Load(result["path"]!.GetValue<string>());
        Assert.Equal("Проверка X", (string?)xml.Root!.Element("SCType")!.Attribute("Caption"));
        Assert.Equal("X", (string?)Assert.Single(xml.Descendants("Address")).Attribute("DefaultValue"));
        var axis = Assert.Single(xml.Descendants("SCType"), e => (string?)e.Attribute("ID") == "AxisX");
        Assert.Equal("Schema", axis.Parent!.Name.LocalName);
        Assert.Contains(axis.Elements("SCType"), e => (string?)e.Attribute("ID") == "Head");
        var wrapper = Assert.Single(xml.Descendants("SCType"), e => (string?)e.Attribute("ID") == "TableWorkpieceWrapper");
        Assert.Equal("Table", (string?)wrapper.Element("SCType")!.Attribute("ID"));
        Assert.Equal("-50", (string?)Assert.Single(xml.Descendants("Min")).Attribute("DefaultValue"));
        Assert.Equal("100", (string?)Assert.Single(xml.Descendants("Max")).Attribute("DefaultValue"));
        var check = SchemeDigest.Inspect(File.ReadAllBytes((string)result["path"]!));
        Assert.Equal("match", check.Status);
        Assert.Equal(check.Calculated, check.Stored);
        xml.Descendants("Max").Single().SetAttributeValue("DefaultValue", "101");
        Assert.Equal("mismatch", SchemeDigest.Inspect(KinematicEditor.Bytes(xml)).Status);
    });

    [Fact]
    public Task ImportsTemplateAndRemovesStaleEditorMetadata() => SwissNativeServer.Run(async call =>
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
        Assert.False(result["machineCoreVerified"]!.GetValue<bool>());
        var saved = XDocument.Load(result["path"]!.GetValue<string>());
        var savedMachine = saved.Root!.Element("SCType")!;
        Assert.Equal("Restored template", (string?)savedMachine.Attribute("Caption"));
        Assert.Equal("-25", (string?)Assert.Single(savedMachine.Descendants("Min")).Attribute("DefaultValue"));
        var version = Assert.Single(savedMachine.Descendants("SCType"), e => (string?)e.Attribute("ID") == "MachineMakerVersion");
        Assert.Same(savedMachine, version.Parent);
        Assert.Equal("19.0.0.5", (string?)version.Attribute("DefaultValue"));
        Assert.Equal("False", (string?)version.Attribute("IsNightBuildVersion"));
        Assert.Equal("False", (string?)version.Attribute("Enabled"));
        Assert.Equal("String", (string?)version.Attribute("Type"));
        Assert.Equal("match", SchemeDigest.Inspect(File.ReadAllBytes((string)result["path"]!)).Status);
        Assert.Single(saved.Root.Elements("SCType"), e => (string?)e.Attribute("ID") == "SchemeContentHash");
        Assert.Equal("X", (string?)Assert.Single(savedMachine.Descendants("Address")).Attribute("DefaultValue"));
        Assert.Equal("100", (string?)Assert.Single(savedMachine.Descendants("Max")).Attribute("DefaultValue"));
    });
}
