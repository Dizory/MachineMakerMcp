using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class NativeGraphEditTests
{
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    private static string PathOf(JsonElement p) => p.GetProperty("path").GetString()!;
    private static string Sha(JsonElement p) => p.GetProperty("sha256").GetString()!;

    [Fact]
    public async Task RewritesTheEmbeddedTreeAndSchemeWhilePreservingSettings()
    {
        var fixture = Json("""
            {"name":"Fixture","nodes":[{"id":"Base","kind":"base"},
             {"id":"Table","kind":"fixed","parent":"Base"}],
             "machineSettings":{"assembly":{"priority":7}}}
            """);
        var donor = Json(await OsdTools.CreateMmmMechanism(Json("""
            {"name":"Carrier","nodes":[{"id":"Base","kind":"base"},
             {"id":"Slide","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X","min":-2,"max":5},
             {"id":"Seat","kind":"fixed","parent":"Slide"}]}
            """),default));
        var project = Json(await OsdTools.CreateMmaProject(default,fixture,includeScheme:true));
        var edits = JsonSerializer.SerializeToElement(new object[] {
            new { op="insert", node="Slide", parent="Table", prefix="Left", donor=new { path=PathOf(donor),sourceSha256=Sha(donor) } },
            new { op="clone", node="LeftSlide", parent="Base", prefix="B", addresses=new { X="X2" } },
            new { op="move", node="BLeftSeat", parent="Table",frame=new[] { 1,0,0,3, 0,1,0,4, 0,0,1,5, 0,0,0,1 } },
            new { op="remove", node="LeftSlide" }
        });
        var edited = Json(await OsdTools.EditNativeGraph(PathOf(project),Sha(project),edits,default,requireSynchronized:true));
        Assert.False(edited.GetProperty("snapshotMayBeStale").GetBoolean());
        var reopened = Json(await OsdTools.ReopenArchiveDefinition(PathOf(edited),Sha(edited),default)).GetProperty("definition");
        var nodes = reopened.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("id").GetString()!);
        Assert.Equal("Table",nodes["BLeftSeat"].GetProperty("parent").GetString());
        Assert.Equal(new double[]{3,4,5},nodes["BLeftSeat"].GetProperty("origin").Deserialize<double[]>());
        Assert.Equal("X2",nodes["BLeftSlide"].GetProperty("address").GetString());
        Assert.DoesNotContain("LeftSlide",nodes.Keys);
        Assert.Equal(7,reopened.GetProperty("machineSettings").GetProperty("assembly").GetProperty("priority").GetInt32());
        using var pack = ZipFile.OpenRead(PathOf(edited));
        var scheme = XElement.Load(pack.GetEntry("MCP/scheme-0000.xml")!.Open());
        Assert.Contains(scheme.Descendants("Address"), n => (string?)n.Attribute("DefaultValue") == "X2");
        Assert.DoesNotContain(scheme.Descendants("Address"), n => (string?)n.Attribute("DefaultValue") == "X");
    }

    [Fact]
    public async Task ReparentsAndRenumbersNativeFollowersWithTheirCommand()
    {
        var fixture = Json("""
          {"name":"Assembly","nodes":[{"id":"Base","kind":"base"},
           {"id":"Table","kind":"fixed","parent":"Base"},
           {"id":"Slide","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X","min":-2,"max":5,"home":0,"design":0},
           {"id":"Follower","kind":"linear","parent":"Base","direction":[1,0,0],"min":-2,"max":5,"drive":{"source":"Slide","ratio":1}}]}
          """);
        var p = Json(await OsdTools.CreateMmmMechanism(fixture,default));
        var edited = Json(await OsdTools.EditNativeGraph(PathOf(p),Sha(p),Json("""
          [{"op":"clone","node":"Slide","parent":"Base","prefix":"New","addresses":{"X":"X2"}},
           {"op":"move","node":"NewSlide","parent":"Table"},{"op":"remove","node":"Slide"}]
          """),default,requireSynchronized:true));
        Assert.Equal("definitionAndXml",edited.GetProperty("synchronization").GetProperty("status").GetString());
        var nodes = Json(await OsdTools.ReopenMmmMechanism(PathOf(edited),Sha(edited),default))
            .GetProperty("draftArguments").GetProperty("definition").GetProperty("nodes")
            .EnumerateArray().ToDictionary(n => n.GetProperty("id").GetString()!);
        Assert.Equal(4,nodes.Count);
        Assert.Equal("Table",nodes["NewFollower"].GetProperty("parent").GetString());
        Assert.Equal("NewSlide",nodes["NewFollower"].GetProperty("drive").GetProperty("source").GetString());
        Assert.Equal("X2",nodes["NewSlide"].GetProperty("address").GetString());
    }

    [Fact]
    public async Task PersistsARodConstraintAndSolvesItsBranchFromTheArchive()
    {
        var input = Json("""
          {"name":"Rod","nodes":[{"id":"Base","kind":"base"},
           {"id":"Input","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X","min":0,"max":6,"home":0,"design":0},
           {"id":"Slider","kind":"linear","parent":"Base","direction":[0,1,0],"address":"Y","min":0,"max":6,"home":4,"design":0}]}
          """);
        var setup = new ArchiveClosureSetup([new("Slider","Input",[0,0,0],DistanceMm:5)], ["Y"],
            Json("""{"Y":5}"""),PositionToleranceMm:1e-6);
        var p = Json(await OsdTools.CreateMmmMechanism(input,default,closedMotion:setup));
        var result = Json(await OsdTools.SampleArchiveMotion(PathOf(p),Sha(p),
            Json("""[{"time":0,"positions":{"X":0}},{"time":2,"positions":{"X":4}}]"""),[0,1,2],default,nodeIds:["Slider"]));
        Assert.Equal("converged",result.GetProperty("status").GetString());
        var frames=result.GetProperty("frames");
        Assert.Equal(5,result.GetProperty("editorFixedPose").GetProperty("Y").GetDouble(),5);
        Assert.Equal(Math.Sqrt(21),frames[1].GetProperty("positions").GetProperty("Y").GetDouble(),5);
        Assert.Equal(3,Assert.Single(frames[2].GetProperty("nodes").EnumerateArray()).GetProperty("position").GetDouble(),5);
    }

    [Fact]
    public async Task RebuildsIdentityGraphInFirstUseOrderAndPreservesForeignNodes()
    {
        var definition = Json("""
          {"name":"Assembly","nodes":[{"id":"Base","kind":"base"},
          {"id":"Table","kind":"fixed","parent":"Base"},
          {"id":"Slide","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X","min":0,"max":40,"home":0,"design":0},
          {"id":"Chuck","kind":"fixed","parent":"Slide"}]}
          """);
        var project = Json(await OsdTools.CreateMmmMechanism(definition,default));
        string path = PathOf(project);
        using (var zip = ZipFile.Open(path,ZipArchiveMode.Update))
        {
            foreach (var e in zip.Entries.Where(e => e.FullName.StartsWith("MCP/")).ToArray()) e.Delete();
            using var stream = zip.GetEntry("mechanismDescription_v2.xml")!.Open();
            var doc = XElement.Load(stream);
            var part = doc.Descendants().Single(e => e.Name.LocalName == "Name" && e.Value == "Slide").Parent!;
            part.Add(new XElement("Extension", new XAttribute("units","vendor"), "saved"));
            stream.SetLength(0);
            stream.Position=0;
            doc.Save(stream,SaveOptions.DisableFormatting);
        }
        var original = OsdTools.Hash(File.ReadAllBytes(path));
        var edits = Json("""
          [{"op":"clone","node":"Slide","parent":"Table","prefix":"L_","addresses":{"X":"X2"}},
           {"op":"move","node":"L_Chuck","parent":"Table","frame":[1,0,0,3,0,1,0,4,0,0,1,5,0,0,0,1]},
           {"op":"remove","node":"Slide"}]
          """);
        var edited = Json(await OsdTools.EditNativeGraph(path, original, edits, default));
        Assert.Equal(3,edited.GetProperty("graphEdits").GetInt32());
        var tree = Json(await OsdTools.ReopenMmmMechanism(PathOf(edited),Sha(edited),default))
            .GetProperty("draftArguments").GetProperty("definition").GetProperty("nodes")
            .EnumerateArray().ToDictionary(n => n.GetProperty("id").GetString()!);
        Assert.Equal(4,tree.Count);
        Assert.Equal("Table", tree["L_Chuck"].GetProperty("parent").GetString());
        Assert.Equal(new double[]{3,4,5},tree["L_Chuck"].GetProperty("origin").Deserialize<double[]>());
        Assert.Equal("X2",tree["L_Slide"].GetProperty("address").GetString());
        using var pack = ZipFile.OpenRead(PathOf(edited));
        var graph = XElement.Load(pack.GetEntry("mechanismDescription_v2.xml")!.Open());
        Assert.Equal("saved",graph.Descendants("Extension").Single().Value);
        var known = new HashSet<string>();
        XNamespace z = "http://schemas.microsoft.com/2003/10/Serialization/";
        foreach (var e in graph.DescendantsAndSelf())
        {
            if (e.Attribute(z+"Id") is { } id) Assert.True(known.Add(id.Value));
            if (e.Attribute(z+"Ref") is { } refer) Assert.Contains(refer.Value,known);
        }
        var cycle = await Assert.ThrowsAsync<McpException>(() => OsdTools.EditNativeGraph(path,original,
            Json("""[{"op":"move","node":"Slide","parent":"Chuck"}]"""),default));
        Assert.Contains("GRAPH_CYCLE",cycle.Message);
        var mma = Json(await OsdTools.CreateMmaProject(default,definition));
        var imported = Json(await OsdTools.EditNativeGraph(PathOf(mma),Sha(mma),JsonSerializer.SerializeToElement(
            new[]{new {op="insert",node="L_Slide",parent="Base",donor=new {path=PathOf(edited),sourceSha256=Sha(edited)}}}),default));
        Assert.Equal(2,Json(await OsdTools.OpenNativeArchive(PathOf(imported),default,Sha(imported))).GetProperty("axisCount").GetInt32());
        Assert.Equal(original,OsdTools.Hash(File.ReadAllBytes(path)));
    }
}
