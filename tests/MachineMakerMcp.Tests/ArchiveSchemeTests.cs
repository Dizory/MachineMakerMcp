using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveSchemeTests
{
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    [Fact]
    public async Task SingleExplicitSwissProjectCarriesBothTiltAxesFiveAxisChannelsAndRebuildableScheme()
    {
        var definition = JsonNode.Parse(OsdTools.GenerateSplitSwissLayout())!["definition"]!;
        definition["machineSettings"] = JsonNode.Parse("""{"simulation":{"method":"smVoxel"}}""");
        var source = StepImageDirectory.CreateKinematicDraft();
        byte[] image = OsdMeshWriter.Encode(new OsdMesh([[0,0,0],[1,0,0],[0,1,0]], [[0,1,2]]),
            ArchiveGraph.Identity(), "SprutCAM", [1,1,1], default);
        string hash = OsdTools.Hash(image);
        source.Write("original.osd", image, hash);
        definition["nodes"]![0]!["image"] = new JsonObject
            { ["path"] = Path.Combine(source.Path, "original.osd"), ["sha256"] = hash };
        JsonElement result;
        try { result = Json(await OsdTools.CreateMmaProject(default, JsonSerializer.SerializeToElement(definition), includeScheme: true)); }
        finally { source.Cleanup(); }
        string path = result.GetProperty("path").GetString()!;
        string sha = result.GetProperty("sha256").GetString()!;
        Assert.Equal("LatheMillingMachineBuilding", result.GetProperty("project").GetProperty("mode").GetString());
        var scheme = result.GetProperty("scheme");
        Assert.Equal(4, scheme.GetProperty("submachines").GetInt32());
        using (var zip = ZipFile.OpenRead(path))
        {
            var graph = XElement.Load(zip.GetEntry("mechanismDescription_v2.xml")!.Open());
            var addresses = graph.Descendants().Where(n => n.Name.LocalName == "Address").Select(n => n.Value);
            Assert.Contains("B1", addresses);
            Assert.Contains("B2", addresses);
            using var xml = new MemoryStream();
            zip.GetEntry("MCP/scheme-0000.xml")!.Open().CopyTo(xml);
            Assert.Equal(scheme.GetProperty("sourceSha256").GetString(), OsdTools.Hash(xml.ToArray()));
            xml.Position = 0;
            var tree = XElement.Load(xml);
            var channels = tree.Descendants("SCType").Where(e => (string?)e.Attribute("Type") == "SubMachine5x")
                .Select(e => (string?)e.Element("Channel")?.Attribute("DefaultValue") + "/" +
                    (string?)e.Element("R1AxisID")?.Attribute("DefaultValue")).Order().ToArray();
            Assert.Equal(["1/AxisB1", "1/AxisB1", "2/AxisB2", "2/AxisB2"], channels);
            Assert.Contains("smVoxel", tree.ToString());
        }
        var frames = Json(await OsdTools.PreviewArchiveKinematics(path, sha, Json("""[{"B1":30},{"B2":45}]"""), default)).GetProperty("frames");
        Assert.Equal(30, frames[0].GetProperty("axisPositions").GetProperty("B1").GetDouble());
        Assert.Equal(45, frames[1].GetProperty("axisPositions").GetProperty("B2").GetDouble());
        var rebuilt = Json(await OsdTools.ExportArchiveScheme(path, sha, default));
        Assert.Equal(scheme.GetProperty("id").GetString(), rebuilt.GetProperty("id").GetString());
        using var pack = ZipFile.OpenRead(rebuilt.GetProperty("archive").GetProperty("path").GetString()!);
        using var restored = new MemoryStream();
        pack.Entries.Single(entry => entry.Name == "Base.osd").Open().CopyTo(restored);
        Assert.Equal(hash, OsdTools.Hash(restored.ToArray()));
        var updates = Json("""{"B1":{"max":71},"B2":{"max":82}}""");
        var revised = Json(await OsdTools.RebuildArchiveMechanism(path, sha, default, updates));
        Assert.NotEqual(path, revised.GetProperty("path").GetString());
        Assert.Equal(sha, OsdTools.Hash(File.ReadAllBytes(path)));
        var revision = XElement.Load(revised.GetProperty("scheme").GetProperty("path").GetString()!);
        foreach (var (address, max) in new[] { ("B1", "71"), ("B2", "82") })
        {
            var parameter = revision.Descendants("Address").Single(e => (string?)e.Attribute("DefaultValue") == address).Parent!;
            Assert.Equal(max, (string?)parameter.Element("Max")?.Attribute("DefaultValue"));
        }
        Assert.Equal(4, revised.GetProperty("scheme").GetProperty("submachines").GetInt32());
    }

    [Fact]
    public async Task SineLinkageHasExplicitFixedProjectionButSourceStillDrivesSequence()
    {
        var input = Json("""
            {"name":"Fixture","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Rot","kind":"rotary","parent":"Base","direction":[0,0,1],"address":"C","min":-15,"max":75,"design":-15,"home":-15},
              {"id":"Ram","kind":"linear","parent":"Base","direction":[1,0,0],"min":2,"max":12,
               "drive":{"source":"Rot","law":{"type":"sine","frequency":2,"phaseDeg":30,"amplitude":10,"offset":2}}}
            ]}
            """);
        var pose = Json("""{"C":30}""");
        await Assert.ThrowsAsync<McpException>(() => OsdTools.CreateMmmMechanism(input, default, archivePose: pose));
        var result = Json(await OsdTools.CreateMmmMechanism(input, default, includeScheme: true, archivePose: pose));
        Assert.Equal(0, result.GetProperty("axes").GetInt32());
        Assert.False(result.GetProperty("fixedPoses")[0].GetProperty("editorMotion").GetBoolean());
        string path = result.GetProperty("path").GetString()!;
        string sha = result.GetProperty("sha256").GetString()!;
        var frames = Json(await OsdTools.PreviewArchiveKinematics(path, sha, Json("""[{"C":-15},{"C":30}]"""), default)).GetProperty("frames");
        Assert.Equal(2, frames[0].GetProperty("nodes")[2].GetProperty("position").GetDouble(), 9);
        Assert.Equal(12, frames[1].GetProperty("nodes")[2].GetProperty("position").GetDouble(), 9);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var scheme = zip.GetEntry("MCP/scheme-0000.xml")!;
            using var stream = scheme.Open();
            stream.WriteByte(0);
        }
        var bad = await Assert.ThrowsAsync<McpException>(() => OsdTools.ExportArchiveScheme(path, OsdTools.Hash(File.ReadAllBytes(path)), default));
        Assert.Contains("SCHEME_CHANGED", bad.Message);
    }
}
