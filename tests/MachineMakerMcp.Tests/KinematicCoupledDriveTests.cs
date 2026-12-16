using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicCoupledDriveTests
{
    private static JsonElement Read(string s) => JsonSerializer.Deserialize<JsonElement>(s);

    private const string Definition = """
        {"name":"Independent commands","nodes":[
          {"id":"Base","kind":"base"},
          {"id":"MasterA","parent":"Base","kind":"rotary","address":"A","direction":[0,0,1],"min":-45,"max":45,"design":10},
          {"id":"MasterB","parent":"Base","kind":"rotary","address":"B","direction":[0,1,0],"min":-50,"max":50,"design":10},
          {"id":"Feed","parent":"Base","kind":"linear","address":"Z","direction":[0,0,1],"min":-10,"max":10,"home":2},
          {"id":"Slide","parent":"Base","kind":"linear","address":"U","direction":[0,1,0],"scale":-1,"min":-100,"max":100,
           "design":1,"origin":[3,4,5]},
          {"id":"Head","parent":"Slide","kind":"rotary","address":"V","direction":[3,4,5],"min":-150,"max":150,"design":5},
          {"id":"Tip","parent":"Head","kind":"fixed","origin":[10,2,4]}]}
        """;

    [Fact]
    public void CompilesIndependentCommandsWithoutSamplingOrReplacingTheInputAddresses()
    {
        const string drives = """
            [{"target":"Slide","offset":3,"terms":[
               {"inputs":{"MasterA":1,"MasterB":-1},
                "law":{"type":"expression","expression":"4*sin(pi*x/180)^2 + 8*cos(pi*x/180)*sin(pi*x/90)"}},
               {"inputs":{"Feed":0.1}}]},
             {"target":"Head","offset":10,"terms":[{"inputs":{"MasterB":-0.5,"MasterA":1.5}}]}]
            """;
        var definition = Read(Definition);
        var original = KinematicTree.Parse(definition);
        var output = Read(OsdTools.CompileCoupledDrives(definition, Read(drives)));
        var generated = output.GetProperty("definition");
        var compiled = KinematicTree.Parse(generated);
        var xml = KinematicXml.Build(compiled, generated, "Fixture", Guid.Empty);
        var state = xml.Descendants("MachineStateParameters").Single().Elements().ToArray();
        Assert.Equal(["A","B","Z"], state.Select(s => (string)s.Element("Address")!.Attribute("DefaultValue")!).ToArray());
        var ids = state.Select(s => (string)s.Attribute("ID")!).ToHashSet();
        Assert.All(xml.Descendants("ParameterName"), e => Assert.Contains((string)e.Attribute("DefaultValue")!, ids));
        Assert.False(output.GetProperty("requiresExternalCoordination").GetBoolean());
        foreach (var (a,b,z) in new[] { (0,0,2), (25,25,-7), (25,-16,9), (-45,50,-10), (45,-50,10) })
        {
            double t = (a - b) * Math.PI / 180;
            double u = 3 + 4*Math.Pow(Math.Sin(t),2) + 8*Math.Cos(t)*Math.Sin(2*t) + z*0.1;
            double v = 10 + 1.5*a - 0.5*b;
            var expected = KinematicPoses.Solve(original, JsonSerializer.SerializeToElement(new { A=a,B=b,Z=z,U=u,V=v }))
                .Single(x => x.Node.Id == "Tip").World;
            var actual = KinematicPoses.Solve(compiled, JsonSerializer.SerializeToElement(new { A=a,B=b,Z=z }))
                .Single(x => x.Node.Id == "Tip").World;
            for (int i = 0; i < expected.Length; i++) Assert.Equal(expected[i], actual[i], 10);
        }
    }

    [Fact]
    public void KeepsBoundedRotaryMotionOnTheDifferenceOfTwoInputs()
    {
        var definition = Read(Definition);
        var result = Read(OsdTools.CompileCoupledDrives(definition, Read("""
            [{"target":"Head","terms":[{"inputs":{"MasterA":1,"MasterB":-1},"xmlTolerance":0.02,
               "law":{"type":"sine","amplitude":1,"frequency":1}}]}]
            """)));
        var original = KinematicTree.Parse(definition);
        var generated = KinematicTree.Parse(result.GetProperty("definition"));
        Assert.InRange(result.GetProperty("drives")[0].GetProperty("sumOfApproximationBounds").GetDouble(),0,0.02);
        var expected = KinematicPoses.Solve(original, JsonSerializer.SerializeToElement(new { A=30,B=-15,V=Math.Sin(Math.PI/4) }))
            .Single(p => p.Node.Id == "Tip").World;
        var actual = KinematicPoses.Solve(generated, Read("""{"A":30,"B":-15}""")).Single(p => p.Node.Id == "Tip").World;
        for (int i = 0; i < 12; i++)
            Assert.InRange(Math.Abs(expected[i]-actual[i]), 0, (i%4 == 3 ? 11 : 1)*0.02*Math.PI/180);
    }

    [Fact]
    public void PreviewsRequestedNonlinearRotaryLawBeforeFittingAndOmitsTheReplacedCommand()
    {
        var definition = Read(Definition);
        var drives = Read("""
            [{"target":"Head","offset":3,"terms":[
                {"inputs":{"MasterA":1,"MasterB":-1},"law":{"type":"expression","expression":"2*sin(x*pi/180)"}},
                {"inputs":{"Feed":0.5}}]}]
            """);
        var result = Read(OsdTools.PreviewMachineKinematics(definition, Read("""{"a":30,"B":-15}"""),
            coupledDrives: drives));
        double v = 4 + Math.Sqrt(2);
        Assert.Equal(v, result.GetProperty("coupledPositions").GetProperty("Head").GetDouble(), 12);
        Assert.False(result.GetProperty("axisPositions").TryGetProperty("V", out _));
        var pose = result.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == "Tip");
        var world = KinematicPoses.Solve(KinematicTree.Parse(definition),
            JsonSerializer.SerializeToElement(new { A = 30, B = -15, V = v })).Single(p => p.Node.Id == "Tip").World;
        var coords = pose.GetProperty("worldMatrix").Deserialize<double[]>()!;
        for (int i = 0; i < world.Length; i++) Assert.Equal(world[i], coords[i], 11);
        var ex = Assert.Throws<McpException>(() => OsdTools.PreviewMachineKinematics(definition,
            Read("""{"v":4}"""), coupledDrives: drives));
        Assert.StartsWith("KINEMATIC_COUPLED_COMMAND", ex.Message);
    }

    [Fact]
    public async Task RebuildsAProjectWithTwoCommandsAndSamplesTheActualInteriorExtremum()
    {
        var drives = Read("""
            [{"target":"Slide","terms":[{"inputs":{"MasterA":1,"MasterB":-1},
              "law":{"type":"expression","expression":"5*cos(pi*x/180)"}}]}]
            """);
        var built = Read(await OsdTools.CreateMmaProject(default, Read(Definition), includeScheme:true, coupledDrives:drives));
        string path = built.GetProperty("path").GetString()!, hash = built.GetProperty("sha256").GetString()!;
        var result = Read(await OsdTools.SampleArchiveMotion(path, hash,
            Read("""[{"time":0,"positions":{"A":-45,"B":45}},{"time":2,"positions":{"A":45,"B":-45}}]"""),
            [0,1,2], default, nodeIds:["Slide"]));
        var middle = result.GetProperty("frames")[1];
        Assert.False(middle.GetProperty("positions").TryGetProperty("U", out _));
        Assert.Equal(5, middle.GetProperty("nodes")[0].GetProperty("position").GetDouble(), 12);
        Assert.Equal(5, middle.GetProperty("coupledPositions").GetProperty("Slide").GetDouble(), 12);
        var xml = built.GetProperty("scheme");
        var restored = Read(await OsdTools.RestoreKinematicDrives(xml.GetProperty("path").GetString()!,
            xml.GetProperty("sourceSha256").GetString()!));
        Assert.True(JsonElement.DeepEquals(drives, restored.GetProperty("draftArguments").GetProperty("coupledDrives")));
        var changed = Read(await OsdTools.RebuildArchiveMechanism(path,hash,default, coupledDrives:
            Read("""[{"target":"Slide","terms":[{"inputs":{"MasterA":0.5,"MasterB":-0.5}}]}]""")));
        var preview = Read(await OsdTools.PreviewArchiveKinematics(changed.GetProperty("path").GetString()!,
            changed.GetProperty("sha256").GetString()!, Read("""[{"A":12,"B":-2}]"""), default));
        Assert.Equal(7, preview.GetProperty("frames")[0].GetProperty("coupledPositions").GetProperty("Slide").GetDouble());
    }

    [Fact]
    public async Task ExactArchivePoseNeedsNoToleranceAndCanReleaseACoupledAxis()
    {
        var drives = Read("""
            [{"target":"Head","terms":[{"inputs":{"MasterA":1,"MasterB":-1},
              "law":{"type":"polynomial","coefficients":[0,0,0.01]}}]}]
            """);
        var built = Read(await OsdTools.CreateMmmMechanism(Read(Definition), default, exactMotion:true,
            archivePose:Read("""{"A":30,"B":-10}"""), coupledDrives:drives));
        string path = built.GetProperty("path").GetString()!, hash = built.GetProperty("sha256").GetString()!;
        var source = Read(await OsdTools.ReopenMmmMechanism(path, hash, default));
        Assert.True(JsonElement.DeepEquals(drives,source.GetProperty("archiveArguments").GetProperty("coupledDrives")));
        var changed = Read(await OsdTools.RebuildArchiveMechanism(path,hash,default,coupledDrives:Read("[]")));
        var preview = Read(await OsdTools.PreviewArchiveKinematics(changed.GetProperty("path").GetString()!,
            changed.GetProperty("sha256").GetString()!, Read("""[{"V":23}]"""), default));
        Assert.Equal(23, preview.GetProperty("frames")[0].GetProperty("axisPositions").GetProperty("V").GetDouble());
    }

    [Theory]
    [InlineData("""{"Slide":1}""","SOURCE")]
    [InlineData("""{"MasterA":3}""","RANGE")]
    [InlineData("""{"MasterA":1,"MasterA":2}""","SOURCE")]
    public void RejectsCyclesDuplicateWeightsAndImpossibleTravel(string inputs, string diagnostic)
    {
        var drives = Read("[{\"target\":\"Slide\",\"terms\":[{\"inputs\":" + inputs + "}]}]");
        var ex = Assert.Throws<McpException>(() => OsdTools.CompileCoupledDrives(Read(Definition), drives));
        Assert.StartsWith("KINEMATIC_COUPLED_" + diagnostic, ex.Message);
    }
}
