using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveEditTransferTests
{
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    [Fact]
    public async Task DrivenGraphBindsCrankAndCounterRotationWithoutExtraCommands()
    {
        var input = Json("""
            {"name":"Fixture","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Rot","kind":"rotary","parent":"Base","direction":[0,0,1],"address":"C","min":-15,"max":75,"design":-15,"home":-15},
              {"id":"Ram","kind":"linear","parent":"Base","direction":[1,0,0],"min":2,"max":12,
               "drive":{"source":"Rot","law":{"type":"sine","frequency":2,"phaseDeg":30,"amplitude":10,"offset":2}}},
              {"id":"Seat","kind":"tool","parent":"Ram","number":1}
            ]}
            """);
        var result = Json(await OsdTools.CreateMmaProject(default, input, includeScheme: true));
        Assert.Equal(1, result.GetProperty("axes").GetInt32());
        Assert.Empty(result.GetProperty("fixedPoses").EnumerateArray());
        using var pack = ZipFile.OpenRead(result.GetProperty("path").GetString()!);
        var graph = XElement.Load(pack.GetEntry("mechanismDescription_v2.xml")!.Open());
        var clones = Assert.Single(graph.Descendants(), n => n.Name.LocalName == "m_ClonedNodes");
        var followers = Assert.Single(clones.Elements()).Elements().Single(e => e.Name.LocalName == "Value");
        Assert.Equal(3, followers.Elements().Count());
        var parameters = graph.Descendants().Where(n => n.Name.LocalName == "AxisParameters" && n.HasElements).ToArray();
        Assert.All(parameters, p => Assert.Equal("C", p.Elements().Single(e => e.Name.LocalName == "Address").Value));
        Assert.Equal([1d,2d,2d,4d], parameters.Select(p => (double)p.Elements().Single(e => e.Name.LocalName == "Scale")).Order());
        Assert.All(graph.Descendants().Where(n => n.Name.LocalName == "DesignTimeValue"), e => Assert.Equal(-15, (double)e));
        var file = Json(await OsdTools.ExportMmmMechanism(result.GetProperty("path").GetString()!,
            result.GetProperty("sha256").GetString()!, 0, default));
        var reopened = Json(await OsdTools.ReopenMmmMechanism(file.GetProperty("path").GetString()!,
            file.GetProperty("sha256").GetString()!, default));
        var original = reopened.GetProperty("draftArguments").GetProperty("definition");
        Assert.True(JsonElement.DeepEquals(input, original));
    }

    [Fact]
    public async Task KeepsSettingsAndBothChannelsAcrossEditorCopies()
    {
        var definition = Json(OsdTools.GenerateSplitSwissLayout()).GetProperty("definition");
        var original = Json(await OsdTools.CreateMmaProject(default, definition, includeScheme: true));
        string initialPath = original.GetProperty("path").GetString()!;
        string initialHash = original.GetProperty("sha256").GetString()!;
        var configured = Json(await OsdTools.RebuildArchiveMechanism(initialPath, initialHash, default,
            machineSettings: Json("""{"simulation":{"method":"smVoxel5d","resolution":"srHigh"},"assembly":{"priority":7}}""")));
        string path = configured.GetProperty("path").GetString()!;
        string sha = configured.GetProperty("sha256").GetString()!;
        var xml = XDocument.Load(configured.GetProperty("scheme").GetProperty("path").GetString()!);
        xml.Root!.Elements("SCType").Single(e => (string?)e.Attribute("ID") == SchemeDigest.Id).Remove();
        var machine = xml.Root.Elements("SCType").Single();
        machine.Element("SubMachinesList")!.Remove();
        machine.Element("Group")!.SetAttributeValue("DefaultValue","Milling");
        foreach (var axis in machine.Element("MachineStateParameters")!.Elements())
            if ((string?)axis.Element("Address")?.Attribute("DefaultValue") is "B1" or "B2")
                axis.Element("Max")!.SetAttributeValue("DefaultValue", "73");
        var folder = StepImageDirectory.CreateKinematicDraft();
        try
        {
            byte[] data = SchemeDigest.SerializeNew(xml);
            folder.Write("edited.xml", data, OsdTools.Hash(data));
            var merged = Json(await OsdTools.MergeArchiveAxisEdits(path, sha, Path.Combine(folder.Path,"edited.xml"),
                OsdTools.Hash(data), ["B1","B2"], default));
            Assert.Equal(73, merged.GetProperty("axisChanges").GetProperty("B2").GetProperty("max").GetDouble());
            Assert.Equal(73, merged.GetProperty("axisChanges").GetProperty("B1").GetProperty("max").GetDouble());
            Assert.Equal(4, merged.GetProperty("scheme").GetProperty("submachines").GetInt32());
            Assert.Contains("smVoxel5d", File.ReadAllText(merged.GetProperty("scheme").GetProperty("path").GetString()!));
            Assert.Equal(sha, OsdTools.Hash(File.ReadAllBytes(path)));

            byte[] copy = File.ReadAllBytes(path);
            using var memory = new MemoryStream();
            memory.Write(copy);
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Update, true))
            {
                foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("MCP/")).ToArray()) entry.Delete();
                using var stream = zip.GetEntry("mechanismDescription_v2.xml")!.Open();
                var graph = XElement.Load(stream);
                var axis = graph.Descendants().Single(e => e.Name.LocalName == "Address" && e.Value == "B2").Parent!;
                axis.Elements().Single(e => e.Name.LocalName == "HasBrake").SetValue(true);
                stream.SetLength(0);
                stream.Position = 0;
                graph.Save(stream);
            }
            byte[] edited = memory.ToArray();
            folder.Write("edited.mma", edited, OsdTools.Hash(edited));
            var restored = Json(await OsdTools.MergeArchiveAxisEdits(path, sha, Path.Combine(folder.Path,"edited.mma"),
                OsdTools.Hash(edited), ["B2"], default));
            Assert.True(restored.GetProperty("axisChanges").GetProperty("B2").GetProperty("hasBrake").GetBoolean());
            Assert.Equal(4, restored.GetProperty("scheme").GetProperty("submachines").GetInt32());
            await Assert.ThrowsAsync<McpException>(() => OsdTools.MergeArchiveAxisEdits(initialPath, initialHash,
                Path.Combine(folder.Path, "edited.mma"), OsdTools.Hash(edited), ["B2"], default));
        }
        finally { folder.Cleanup(); }
    }
}
