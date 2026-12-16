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

    [Fact]
    public void CompilesSixIndependentInputsWithSparseVerification()
    {
        const int dimension = 6;
        var addresses = Enumerable.Range(1, dimension).Select(i => "X" + i).ToArray();
        var nodes = new List<object> { new { id = "Base", kind = "base" } };
        string parent = "Base";
        for (int i = 0; i < dimension; i++)
        {
            string id = "Slide" + i;
            nodes.Add(new { id, parent, kind = "linear", direction = new[] { 1, 0, 0 },
                address = addresses[i], min = -1, max = 1, scale = i % 2 == 0 ? 1 : -1 });
            parent = id;
        }
        nodes.Add(new { id = "Follower", parent = "Base", kind = "linear", direction = new[] { 1, 0, 0 },
            address = "U", min = -25, max = 25 });
        var definition = JsonSerializer.SerializeToElement(new { name = "Six drives", nodes });
        KinematicClosure[] goals = [new("Follower", parent, [0, 0, 0])];
        var response = JsonSerializer.Deserialize<JsonElement>(OsdTools.CompileMultiInputLinkage(
            definition, goals, addresses, ["U"]));
        Assert.True(response.GetProperty("status").GetString() == "sampled_within_tolerances", response.ToString());
        Assert.Equal("sparse", response.GetProperty("sampling").GetString());
        Assert.InRange(response.GetProperty("trainingSamples").GetInt32(), 1, 150);
        var compiled = KinematicTree.Parse(response.GetProperty("definition"));
        var commands = JsonSerializer.SerializeToElement(new { X1 = 0.1, X2 = -0.11, X3 = 0.12, X4 = 0.3, X5 = -0.21, X6 = 0.2 });
        var poses = KinematicPoses.Solve(compiled, commands).ToDictionary(p => p.Node.Id);
        Assert.InRange(KinematicSolve.Measure(poses, goals[0]).PositionErrorMm!.Value, 0, 0.01);
        Assert.Equal(addresses, compiled.Nodes.Where(n => n.Address != null).Select(n => n.Address));
    }
}
