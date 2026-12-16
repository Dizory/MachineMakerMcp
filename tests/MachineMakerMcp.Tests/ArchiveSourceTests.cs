using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveSourceTests
{
    private static JsonObject Model(StepImageDirectory folder)
    {
        var mesh = new KinematicSolidMesh();
        mesh.Box([0, 0, 0], [20, 10, 5]);
        byte[] bytes = mesh.Encode([.2, .5, .8], default);
        string digest = OsdTools.Hash(bytes);
        folder.Write("local.osd", bytes, digest);
        return new JsonObject { ["path"] = Path.Combine(folder.Path, "local.osd"), ["sha256"] = digest };
    }

    [Fact]
    public async Task ReopensOriginalPoseAcrossAssemblyAndExportAndRejectsChangedDescription()
    {
        var folder = StepImageDirectory.CreateKinematicDraft();
        var input = JsonNode.Parse("""
            {"name":"Fixture","nodes":[{"id":"Base","kind":"base"},
            {"id":"Tilt","kind":"rotary","address":"A","direction":[1,0,0],"parent":"Base",
             "min":0,"max":90,"home":15,"origin":[3,4,5]}],
             "toolChange":{"positions":{"A":30},"mode":"Anyway","outputMode":"RefPoint"},
             "machineSettings":{"simulation":{"method":"smVoxel"}},
             "leads":{"approach":[{"name":"Approach","avoidCollisions":true}],"retract":[{"name":"Back","command":"A0"}]}}
            """)!;
        var image = Model(folder);
        string expected = image["sha256"]!.GetValue<string>();
        image["frame"] = "machineHome";
        input["nodes"]![1]!["image"] = image;
        using var created = JsonDocument.Parse(await OsdTools.CreateMmaProject(default, JsonSerializer.SerializeToElement(input)));
        folder.Cleanup();
        var result = created.RootElement;
        string path = result.GetProperty("path").GetString()!;
        string sha = result.GetProperty("sha256").GetString()!;
        Assert.Equal(new[] { "machineSettings.simulation.method", "toolChange.mode" },
            result.GetProperty("schemeOnly").EnumerateArray().Select(e => e.GetString()).Order());
        var settings = result.GetProperty("project").GetProperty("motionSettings");
        Assert.Equal("A(30)", settings.GetProperty("toolChangeState").GetString());
        Assert.Equal("RefPoint", settings.GetProperty("toolChangeOutputMode").GetString());
        Assert.Equal("Auto", settings.GetProperty("approach")[0].GetProperty("command").GetString());
        Assert.Equal("A0", settings.GetProperty("retract")[0].GetProperty("command").GetString());
        Assert.True(settings.GetProperty("editedManually").GetBoolean());
        using (var zip = ZipFile.OpenRead(path))
        using (var reader = new StreamReader(zip.GetEntry(ArchiveSource.Entry(0))!.Open()))
            Assert.DoesNotContain("local.osd", await reader.ReadToEndAsync());

        using var exported = JsonDocument.Parse(await OsdTools.ExportMmmMechanism(path, sha, 0, default));
        var mechanism = new { path = exported.RootElement.GetProperty("path").GetString(),
            sha256 = exported.RootElement.GetProperty("sha256").GetString() };
        using var assembled = JsonDocument.Parse(await OsdTools.CreateMmaProject(default,
            mechanisms: JsonSerializer.SerializeToElement(new[] { mechanism }), name: "Second"));
        using var opened = JsonDocument.Parse(await OsdTools.ReopenArchiveDefinition(
            assembled.RootElement.GetProperty("path").GetString()!, assembled.RootElement.GetProperty("sha256").GetString()!, default));
        var restored = opened.RootElement.GetProperty("definition");
        var recovered = restored.GetProperty("nodes")[1].GetProperty("image");
        Assert.Equal("machineHome", recovered.GetProperty("frame").GetString());
        Assert.Equal(expected, OsdTools.Hash(await File.ReadAllBytesAsync(recovered.GetProperty("path").GetString()!)));
        Assert.Equal("smVoxel", restored.GetProperty("machineSettings").GetProperty("simulation").GetProperty("method").GetString());
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("mechanismDescription_v2.xml")!;
            using var stream = entry.Open();
            stream.Seek(0, SeekOrigin.End);
            stream.WriteByte(32);
        }
        var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.ReopenArchiveDefinition(path,
            OsdTools.Hash(File.ReadAllBytes(path)), default));
        Assert.Contains("MMA_SOURCE_STALE", error.Message);
    }

    [Fact]
    public async Task SwissRestoreChecksMechanismGuidAndKeepsEditedPoseAndExplicitOverrides()
    {
        var folder = StepImageDirectory.CreateKinematicDraft();
        var input = JsonNode.Parse("""
            {"name":"Swiss","swiss":{"layout":"A","maxD":30,"maxZ":100,"thickness":12,"bCenter":[0,0,20],
             "axes":{"X1":{"min":-10,"max":10},"Y1":{"min":-10,"max":10},"X2":{"min":-10,"max":10},
             "Z1":{"min":-10,"max":10},"C1":{"min":-180,"max":180},"Z2":{"min":0,"max":100},
             "C2":{"min":-180,"max":180},"B":{"min":0,"max":90,"control":"Manual","increment":0.5,"hasBrake":true}},
             "tools":[{"group":"AxialTools","slot":1,"number":5,"origin":[1,2,3]}]},
             "toolChange":{"positions":{"B":30},"mode":"Anyway"}}
            """)!;
        input["images"] = new JsonObject { ["AxisX1"] = Model(folder) };
        var definition = JsonSerializer.SerializeToElement(input);
        using var archive = JsonDocument.Parse(await OsdTools.CreateMmaProject(default, definition));
        var mma = archive.RootElement;
        string path = mma.GetProperty("path").GetString()!, sha = mma.GetProperty("sha256").GetString()!;
        Assert.Equal("MM19_SWISS_RESETS_AXIS_PARAMETERS", mma.GetProperty("project").GetProperty("editorWarnings")[0].GetString());
        using var zip = ZipFile.OpenRead(path);
        using var graph = zip.GetEntry("mechanismDescription_v2.xml")!.Open();
        string guid = XElement.Load(graph).Descendants().First(e => e.Name.LocalName == "Mechanisms")
            .Elements().Single().Elements().Single(e => e.Name.LocalName == "GUID").Value;
        using var generated = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(definition, editorReady: true));
        string original = generated.RootElement.GetProperty("path").GetString()!;
        string editedPath = Path.Combine(Path.GetDirectoryName(original)!, "copy.xml");
        var edited = XDocument.Load(original);
        edited.Root!.Elements().Where(e => (string?)e.Attribute("ID") == SchemeDigest.Id).Remove();
        var axis = edited.Descendants("AxisBPos").Single();
        axis.Element("AxisControl")!.Remove();
        axis.Element("HasBrake")!.Remove();
        axis.Element("Incr")!.SetAttributeValue("DefaultValue", "0.25");
        edited.Descendants("ToolChangeMachineState").Single().SetAttributeValue("DefaultValue", "B45");
        edited.Descendants("ToolChange").Single().Remove();
        async Task<string> Restore()
        {
            byte[] data = SchemeDigest.SerializeNew(edited);
            await File.WriteAllBytesAsync(editedPath, data);
            return await OsdTools.RestoreSwissArchiveSettings(path, sha, editedPath, OsdTools.Hash(data));
        }
        Assert.Contains("MMA_SWISS_IDENTITY", (await Assert.ThrowsAsync<McpException>(Restore)).Message);
        edited.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == "MechanismGuid").SetAttributeValue("DefaultValue", guid);
        using var response = JsonDocument.Parse(await Restore());
        var final = XDocument.Load(response.RootElement.GetProperty("draft").GetProperty("path").GetString()!);
        var b = final.Descendants("AxisBPos").Single();
        Assert.Equal("Manual", (string?)b.Element("AxisControl")!.Attribute("DefaultValue"));
        Assert.Equal("True", (string?)b.Element("HasBrake")!.Attribute("DefaultValue"));
        Assert.Equal("0.25", (string?)b.Element("Incr")!.Attribute("DefaultValue"));
        Assert.Equal("B45", (string?)final.Descendants("ToolChangeMachineState").Single().Attribute("DefaultValue"));
        Assert.Equal("Anyway", (string?)final.Descendants("ToolChange").Single().Element("Using")!.Attribute("DefaultValue"));
        folder.Cleanup();
    }
}
