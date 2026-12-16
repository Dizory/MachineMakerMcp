using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using Xunit;

namespace MachineMakerMcp.Tests;

public sealed class MechanismLibraryTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("MmmLibrary-");
    private readonly HashSet<string> created = [];
    private JsonElement Output(string json)
    {
        var item = JsonSerializer.Deserialize<JsonElement>(json);
        var path = item.GetProperty("path").GetString()!;
        created.Add(path);
        Assert.Equal(OsdTools.Hash(File.ReadAllBytes(path)), item.GetProperty("sha256").GetString());
        Assert.False(item.GetProperty("editorVerified").GetBoolean());
        return item;
    }

    [Fact]
    public async Task FromExplicitTreeThroughLibraryAndAssemblyPreservesGeometryJointsAndReferences()
    {
        var source = Path.Combine(root.FullName, "solid.osd");
        var data = StepFacetImage.Encode(new([], 1, 2, [new(3, [], [[0d, 0d, 0d], [8d, 0d, 0d], [0d, 12d, 0d]])]), default);
        File.WriteAllBytes(source, data);
        var definition = JsonSerializer.SerializeToElement(new
        {
            name = "Bench",
            nodes = new object[]{
            new {id="Base",kind="base"},
            new {id="AxisX",kind="linear",parent="Base",address="X",direction=new[]{1,0,0},
                min=-100,max=200,home=0,origin=new[]{12,34,56},image=new {path=source,sha256=OsdTools.Hash(data)}},
            new {id="Mount",kind="tool",number=1,parent="AxisX"}
        }
        });
        var first = Output(await OsdTools.CreateMmmMechanism(definition, default));
        string path = first.GetProperty("path").GetString()!, sha = first.GetProperty("sha256").GetString()!;
        var view = JsonSerializer.Deserialize<JsonElement>(await OsdTools.InspectMmmMechanism(path, default, "HasBrake"));
        Assert.Equal("MillingMachine", view.GetProperty("project").GetProperty("mechanismType").GetString());
        string id = view.GetProperty("fields")[0].GetProperty("id").GetString()!;
        var frames = JsonSerializer.Deserialize<JsonElement>(await OsdTools.InspectMmmMechanism(path, default, "Position"));
        string position = frames.GetProperty("fields").EnumerateArray().Single(f =>
            f.GetProperty("value").GetString() == "34" && f.GetProperty("path").GetString()!.Contains("/Position["))
            .GetProperty("id").GetString()!;
        var edits = JsonSerializer.SerializeToElement(new object[] { new { id, expected = "false", value = true },
            new { id=position, expected="34", value=38 } });
        var edited = Output(await OsdTools.EditMmmMechanism(path, sha, default, edits, regeneratePreview: true));
        Assert.Equal(sha, OsdTools.Hash(File.ReadAllBytes(path)));
        var pins = JsonSerializer.SerializeToElement(new[] { new { path = edited.GetProperty("path"), sha256 = edited.GetProperty("sha256") } });
        var assembled = Output(await OsdTools.CreateMmaProject(default, mechanisms: pins, name: "Mill A"));
        Assert.Equal("MillingMachineBuilding", assembled.GetProperty("project").GetProperty("mode").GetString());
        string file = assembled.GetProperty("path").GetString()!, digest = assembled.GetProperty("sha256").GetString()!;
        await Assert.ThrowsAsync<McpException>(() => OsdTools.ExportMmmMechanism(file, sha, 0, default));
        var exported = Output(await OsdTools.ExportMmmMechanism(file, digest, 0, default));
        using var archive = ZipFile.OpenRead(exported.GetProperty("path").GetString()!);
        using var stream = archive.GetEntry("mechanismDescription_v2.xml")!.Open();
        var graph = XElement.Load(stream);
        XNamespace z = "http://schemas.microsoft.com/2003/10/Serialization/";
        var ids = new HashSet<string>();
        foreach (var e in graph.DescendantsAndSelf())
        {
            if (e.Attribute(z + "Id") is { } identity) Assert.True(ids.Add(identity.Value));
            if (e.Attribute(z + "Ref") is { } reference) Assert.Contains(reference.Value, ids);
        }
        Assert.Equal("true", graph.Descendants().Single(e => e.Name.LocalName == "HasBrake").Value);
        Assert.Contains(graph.Descendants(), e => e.Name.LocalName == "m13" && e.Value == "38");
        Assert.Contains(graph.Descendants(), e => e.Name.LocalName == "Direction" && e.Elements().First().Value == "1");
        Assert.Contains(graph.Descendants(), e => e.Name.LocalName == "ConnectorApplication" && e.Value.Contains("TMillToolHolder"));
        using var image = archive.Entries.Single(e => e.FullName.EndsWith(".osd")).Open();
        using var copy = new MemoryStream();
        image.CopyTo(copy);
        Assert.Equal(data, copy.ToArray());
        using var png = archive.GetEntry("mechanism_preview.png")!.Open();
        byte[] signature = new byte[8];
        png.ReadExactly(signature);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, signature);
    }

    [Fact]
    public async Task ReopensTiltAboutLocalZWithCompensationAndAnOffCenterTool()
    {
        var source = JsonSerializer.SerializeToElement(new
        {
            name = "Tilt",
            nodes = new object[]{
            new {id="Base",kind="base"},
            new {id="Tilt",kind="rotary",parent="Base",address="B",control="Manual",
                direction=new[]{0,1,0},min=0,max=90,origin=new[]{2,3,4}},
            new {id="Tip",kind="tool",number=11,parent="Tilt",origin=new[]{0,0,20}}
        }
        });
        var saved = Output(await OsdTools.CreateMmmMechanism(source, default));
        var view = JsonSerializer.Deserialize<JsonElement>(await OsdTools.ReopenMmmMechanism(
            saved.GetProperty("path").GetString()!, saved.GetProperty("sha256").GetString()!, default));
        var definition = view.GetProperty("draftArguments").GetProperty("definition");
        var tree = KinematicTree.ForPreview(definition);
        Assert.Equal(11, tree.Nodes.Single(n => n.Id == "Tip").Number);
        var tip = KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(new { B = 90 })).Single(p => p.Node.Id == "Tip");
        Assert.Equal(22, tip.World[3], 8);
        Assert.Equal(3, tip.World[7], 8);
        Assert.Equal(4, tip.World[11], 8);
    }

    [Fact]
    public async Task NewRobotCellAcceptsIndependentPlacedUnitAndKeepsRobotReferences()
    {
        var nodes = new List<object> { new { id = "Base", kind = "base" } };
        for (int i = 1; i <= 6; i++)
            nodes.Add(new
            {
                id = "Joint" + i,
                kind = "rotary",
                address = "J" + i,
                min = -180,
                max = 180,
                home = 0,
                origin = new[] { 0, 0, 50 },
                direction = new[] { 0, 0, 1 },
                parent = i == 1 ? "Base" : "Joint" + (i - 1)
            });
        var body = Output(await OsdTools.CreateMmmMechanism(JsonSerializer.SerializeToElement(
            new { name = "Fixture", group = "Robot", nodes = nodes.Take(1) }), default));
        var placement = ArchiveGraph.Identity();
        placement[3] = 185;
        var pins = JsonSerializer.SerializeToElement(new[]{new {path=body.GetProperty("path"),
            sha256=body.GetProperty("sha256"),placement}});
        var cell = Output(await OsdTools.CreateMmaProject(default,
            JsonSerializer.SerializeToElement(new { name = "Arm", group = "Robot", nodes }), pins));
        Assert.Equal(2, cell.GetProperty("project").GetProperty("mechanisms").GetInt32());
        using var archive = ZipFile.OpenRead(cell.GetProperty("path").GetString()!);
        using var stream = archive.GetEntry("mechanismDescription_v2.xml")!.Open();
        var graph = XElement.Load(stream);
        Assert.Contains(graph.Descendants(), e => e.Name.LocalName == "ConnectionA6" && e.HasAttributes);
        Assert.Contains(graph.Descendants(), e => e.Name.LocalName == "m03" && e.Value == "185");
    }

    public void Dispose()
    {
        foreach (var file in created)
        {
            File.Delete(file);
            Directory.Delete(Path.GetDirectoryName(file)!);
        }
        Directory.Delete(root.FullName, true);
    }
}
