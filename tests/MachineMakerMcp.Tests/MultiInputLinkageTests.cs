using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class MultiInputLinkageTests
{
    [Fact]
    public async Task ExportsRodBetweenTwoRealSlidesAndADifferentialWithoutAPathCommand()
    {
        var definition = JsonSerializer.Deserialize<JsonElement>("""
        {"name":"Independent slides","nodes":[
          {"id":"Base","kind":"base"},
          {"id":"Slide","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X","min":-14,"max":14,"home":3},
          {"id":"Counter","kind":"linear","parent":"Base","direction":[1,0,0],"address":"U","min":-14,"max":14,"home":-4},
          {"id":"Rod","kind":"linear","parent":"Counter","direction":[0,1,0],"address":"V","min":90,"max":110,"home":100},
          {"id":"InputX","kind":"rotary","parent":"Base","direction":[0,0,1],"min":-40,"max":40,"drive":{"source":"Slide","ratioUnit":"degPerMm","ratio":2}},
          {"id":"InputU","kind":"rotary","parent":"InputX","direction":[0,0,-1],"min":-50,"max":50,"drive":{"source":"Counter","ratioUnit":"degPerMm","ratio":3}},
          {"id":"Diff","kind":"rotary","parent":"Base","direction":[0,0,1],"min":-90,"max":90,"address":"A"},
          {"id":"Nose","kind":"tool","parent":"Rod","number":1},
          {"id":"Fixture","kind":"workpiece","parent":"Diff","number":1}
        ]}
        """);
        KinematicClosure[] goals = [new("Rod","Slide",[0,0,0], DistanceMm: 100),
            new("Diff","InputU",TargetRotation: [0,0,0])];
        var result = JsonSerializer.Deserialize<JsonElement>(OsdTools.CompileMultiInputLinkage(
            definition, goals, ["X", "U"], ["V", "A"]));
        Assert.True(result.GetProperty("status").GetString() == "sampled_within_tolerances", result.ToString());
        var compiled = result.GetProperty("definition");
        var commands = JsonSerializer.SerializeToElement(new { X = 8.63, U = -11.75 });
        var poses = KinematicPoses.Solve(KinematicTree.Parse(compiled), commands).ToDictionary(p => p.Node.Id);
        Assert.InRange(Math.Abs(poses["Rod"].World[7] - Math.Sqrt(10000 - Math.Pow(8.63 + 11.75, 2))), 0, 0.01);
        Assert.InRange(KinematicSolve.Measure(poses, goals[1]).AngleErrorDeg!.Value, 0, 0.01);
        var draft = JsonSerializer.Deserialize<JsonElement>(await OsdTools.CreateKinematicDraft(compiled, editorReady: true));
        Assert.False(draft.GetProperty("requiresExternalCoordination").GetBoolean());
        var xml = XDocument.Load(draft.GetProperty("path").GetString()!);
        Assert.Equal(["U","X"], xml.Descendants("Address").Select(e => (string)e.Attribute("DefaultValue")!).Order());
        var fromDisk = JsonSerializer.SerializeToElement(new
        {
            template = new { path = draft.GetProperty("path"), sha256 = draft.GetProperty("sourceSha256") }
        });
        var replay = JsonSerializer.Deserialize<JsonElement>(await OsdTools.PreviewKinematicTemplate(fromDisk, commands));
        var reloaded = replay.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("id").GetString()!);
        Assert.InRange(Math.Abs(reloaded["Rod"].GetProperty("coordinatesMm")[1].GetDouble() -
            Math.Sqrt(10000 - Math.Pow(8.63 + 11.75, 2))), 0, 0.01);
        Assert.InRange(Math.Abs(reloaded["Diff"].GetProperty("worldMatrix")[0].GetDouble() -
            Math.Cos((2 * 8.63 + 3 * 11.75) * Math.PI / 180)), 0, 1e-5);
        Assert.Contains("INPUT", Assert.Throws<McpException>(() => OsdTools.CompileMultiInputLinkage(
            definition, goals, ["X","x"], ["V","A"])).Message);
    }
}
