using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicBranchTests
{
    [Fact]
    public async Task EditOnCopyPreservesSettingsAndRejectsBrokenReferences()
    {
        using var source = JsonDocument.Parse("""
            {"name":"Edit fixture","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Old","kind":"linear","address":"U","direction":[1,0,0],"parent":"Base","min":-20,"max":30},
              {"id":"Head","kind":"tool","parent":"Old","number":1},
              {"id":"Table","kind":"workpiece","parent":"Base","number":1}
            ],"submachines":[{"id":"Pair","channel":1,"toolNode":"Head","workpieceNode":"Table","xAxis":"Old"}]}
            """);
        var original = JsonNode.Parse(await OsdTools.CreateKinematicDraft(source.RootElement))!;
        string path = (string)original["path"]!;
        var report = JsonNode.Parse(await OsdTools.InspectKinematicTemplate(path))!;
        string digest = (string)report["template"]!["sha256"]!;
        Assert.Equal((string)original["sourceSha256"]!, digest);
        Assert.Equal("U", (string)report["axes"]![0]!["address"]!);
        var request = JsonNode.Parse("""
            {"name":"Moved head","images":{},"edits":[
              {"op":"add","parent":"Schema","nodes":[
                {"id":"Slide","kind":"linear","parent":"Base","address":"X","direction":[1,0,0],"min":-12,"max":25}]},
              {"op":"axis","id":"Slide","channel":2,"direction":[0,-2,0],"rapidFeed":8000},
              {"op":"move","id":"Head","parent":"Slide"},
              {"op":"frame","id":"Head","origin":[2,0,0],"rotation":[0,0,0]},
              {"op":"value","path":"Schema/Slide/Head/Matrix/T1","value":3.5},
              {"op":"caption","id":"Slide","value":"New slide"},
              {"op":"remove","id":"Old"}
            ]}
            """)!;
        request["template"] = report["template"]!.DeepClone();
        Task<string> Build() => OsdTools.CreateKinematicDraft(JsonSerializer.SerializeToElement(request));
        var error = await Assert.ThrowsAsync<McpException>(Build);
        Assert.Contains("dangling reference", error.Message);
        request["submachines"] = JsonNode.Parse("""[{"id":"Pair","xAxis":"Slide","channel":2}]""");
        var result = JsonNode.Parse(await Build())!;
        string output = (string)result["path"]!;
        Assert.NotEqual(path, output);
        var xml = XDocument.Load(output);
        Assert.Equal("X", (string?)Assert.Single(xml.Descendants("Address")).Attribute("DefaultValue"));
        var slide = xml.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == "Slide");
        Assert.Equal("New slide", (string?)slide.Attribute("Caption"));
        Assert.Equal("-1", (string?)slide.Element("Direction")!.Element("Y")!.Attribute("DefaultValue"));
        Assert.Equal("8000", (string?)slide.Element("RapidFeed")!.Attribute("DefaultValue"));
        var head = slide.Elements("SCType").Single(e => (string?)e.Attribute("ID") == "Head");
        Assert.Equal(3.5, (double)head.Element("Matrix")!.Element("SCType")!.Attribute("DefaultValue")!);
        Assert.Equal("Slide", (string?)Assert.Single(xml.Descendants("XAxisID")).Attribute("DefaultValue"));
        Assert.Equal(digest, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))));
        request["edits"] = JsonNode.Parse("""[{"op":"move","id":"Old","parent":"Old"}]""");
        Assert.Contains("cycle", (await Assert.ThrowsAsync<McpException>(Build)).Message);
        request.AsObject().Remove("submachines");
        request["edits"] = JsonNode.Parse("""
            [{"op":"add","parent":"Old","nodes":[
              {"id":"Cam","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X","min":-20,"max":20},
              {"id":"Lift","kind":"linear","parent":"Base","direction":[0,0,1],"min":0,"max":5,
               "drive":{"source":"Cam","law":{"type":"polynomial","coefficients":[0,0,0.01]},"xmlTolerance":0.1}}
            ]}]
            """);
        var chain = JsonNode.Parse(await Build())!;
        var law = chain["nonlinearDrives"]![0]!;
        Assert.Equal("Lift", (string)law["nodeId"]!);
        Assert.InRange((double)law["approximation"]!["maximumErrorMm"]!, 0, 0.1);
        Assert.False((bool)chain["requiresExternalCoordination"]!);
        request["axes"] = JsonNode.Parse("""[{"id":"CamPos","max":50}]""");
        Assert.Contains("drive parameters", (await Assert.ThrowsAsync<McpException>(Build)).Message);
    }
}
