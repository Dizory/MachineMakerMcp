using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicLinkageTests
{
    [Fact]
    public async Task KeepsPhysicalMasterAndRodLengthOnMovingBed()
    {
        var definition = JsonSerializer.Deserialize<JsonElement>("""
        {"name":"Compound slide","nodes":[
            {"id":"Base","kind":"base"},
            {"id":"Bed","kind":"linear","parent":"Base","direction":[0,0,1],"address":"Z","min":-50,"max":50},
            {"id":"Slide","kind":"linear","parent":"Bed","direction":[1,0,0],"address":"X","min":-12,"max":18,"home":5},
            {"id":"Link","kind":"linear","parent":"Bed","direction":[0,1,0],"address":"V","min":90,"max":110,"home":99},
            {"id":"Nose","kind":"tool","parent":"Link","number":1},
            {"id":"Table","kind":"workpiece","parent":"Bed","number":1}
        ]}
        """);
        KinematicClosure[] goals = [
            new("Link", "Slide", [0,0,0], DistanceMm: 100),
            new("Link", "Bed", [0,0,0], LineDirection: [0,2,0]),
            new("Slide", "Bed", [0,0,0], PlaneNormal: [0,0,3])];
        var positions = JsonSerializer.SerializeToElement(new { X = 8.6, Z = -17 });
        var pose = JsonSerializer.Deserialize<JsonElement>(OsdTools.SolveClosedKinematics(definition, goals, ["V"], positions));
        Assert.Equal("converged", pose.GetProperty("status").GetString());
        var solved = pose.GetProperty("positions").GetProperty("V").GetDouble();
        Assert.InRange(Math.Abs(solved - Math.Sqrt(10000 - 8.6 * 8.6)), 0, 0.001);
        Assert.Equal(3, pose.GetProperty("measurements").GetArrayLength());
        var impossible = JsonSerializer.Deserialize<JsonElement>(OsdTools.SolveClosedKinematics(
            definition, [goals[0] with { DistanceMm = 250 }], ["V"], positions));
        Assert.Equal("not_converged", impossible.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, impossible.GetProperty("previewArguments").ValueKind);
        var report = JsonSerializer.Deserialize<JsonElement>(OsdTools.CompileKinematicLinkage(definition, goals, "X", ["V"]));
        Assert.Equal("sampled_within_tolerances", report.GetProperty("status").GetString());
        var compiled = report.GetProperty("definition");
        var expanded = KinematicDriveExport.Expand(KinematicTree.Parse(compiled));
        var frames = KinematicPoses.Solve(expanded, positions).ToDictionary(p => p.Node.Id);
        Assert.InRange(Math.Abs(solved - frames["Link"].World[7]), 0, 0.1);
        Assert.Equal(-17, frames["Nose"].World[11], 6);
        var mechanism = JsonSerializer.Deserialize<JsonElement>(await OsdTools.CreateMmmMechanism(compiled, default,
            includeScheme: true, archivePose: positions));
        var draft = mechanism.GetProperty("scheme");
        Assert.False(mechanism.GetProperty("fixedPoses")[0].GetProperty("editorMotion").GetBoolean());
        Assert.False(draft.GetProperty("requiresExternalCoordination").GetBoolean());
        var xml = XDocument.Load(draft.GetProperty("path").GetString()!);
        Assert.Equal(["X","Z"], xml.Descendants("Address").Select(e => (string)e.Attribute("DefaultValue")!).Order());
        Assert.Contains("MULTIPLE_INPUTS", Assert.Throws<McpException>(() =>
            OsdTools.CompileKinematicLinkage(definition, [goals[0] with { ReferenceNodeId = "Base" }], "X", ["V"])).Message);
    }
}
