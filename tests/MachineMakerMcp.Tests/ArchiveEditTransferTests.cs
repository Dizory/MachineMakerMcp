using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveEditTransferTests
{
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    [Fact]
    public async Task EveryXmlOnlyScalarCanBeTransferredIntoAnArchiveAndReopened()
    {
        var catalog = Json(OsdTools.ListMachineSettings()).GetProperty("archiveFields");
        var paths = catalog.EnumerateArray().Where(f => f.GetProperty("nativeMember").ValueKind == JsonValueKind.Null)
            .Select(f => f.GetProperty("path").GetString()!).ToArray();
        var expected = Json("""
            {"files":{"postprocessor":"Example.sppx","interpreter":"Example.snci"},
             "assembly":{"priority":511,"reordering":"ToolChanges"},
             "radiusCompensation":{"normalApproach":true,"sharpCornerDeg":45},
             "toolFrame":{"format":"Quaternion","machineStateFlags":true,"contactNormal":true},
             "arcs":{"middleOrientation":true},"robot":{"wristToleranceDeg":1.5},
             "simulation":{"method":"smVoxel5d","checkSpindleDirection":true,"activePartOnly":true}}
            """);
        Assert.Equal(expected.EnumerateObject().SelectMany(g => g.Value.EnumerateObject().Select(f => g.Name + "." + f.Name))
            .Order(StringComparer.Ordinal), paths.Order(StringComparer.Ordinal));
        var setup = JsonSerializer.SerializeToElement(new
        {
            joints = Enumerable.Range(0, 6).Select(i => new { point = new[] { i * 10, 0, 0 },
                direction = new[] { 0, 0, 1 }, min = -90, max = 90 }),
            flange = new { point = new[] { 60, 0, 0 } },
            links = new { joint21 = new { point = new[] { 15, 5, 0 } }, joint22 = new { point = new[] { 20, 5, 0 } } }
        });
        var layout = Json(OsdTools.GenerateSpecializedRobotLayout("Fixture", "Robot6AxesHeavyDuty", setup));
        var input = layout.GetProperty("archiveArguments").GetProperty("definition");
        var original = Json(await OsdTools.CreateMmaProject(default, input, includeScheme: true));
        var xml = XDocument.Load(original.GetProperty("scheme").GetProperty("path").GetString()!);
        xml.Root!.Elements("SCType").Single(e => (string?)e.Attribute("ID") == SchemeDigest.Id).Remove();
        KinematicMachineSettings.Apply(xml.Root.Elements("SCType").Single(), expected);
        var folder = StepImageDirectory.CreateKinematicDraft();
        try
        {
            byte[] data = SchemeDigest.SerializeNew(xml);
            folder.Write("edited.xml", data, OsdTools.Hash(data));
            var result = Json(await OsdTools.MergeArchiveAxisEdits(original.GetProperty("path").GetString()!,
                original.GetProperty("sha256").GetString()!, Path.Combine(folder.Path,"edited.xml"),
                OsdTools.Hash(data), [], default, settings: paths));
            var reopened = Json(await OsdTools.ReopenArchiveDefinition(result.GetProperty("path").GetString()!,
                result.GetProperty("sha256").GetString()!, default));
            var stored = reopened.GetProperty("definition").GetProperty("machineSettings");
            var scheme = XDocument.Load(result.GetProperty("scheme").GetProperty("path").GetString()!);
            var written = JsonSerializer.SerializeToElement(KinematicMachineSettings.Describe(
                scheme.Root!.Elements("SCType").Single(e => e.Element("Schema") != null)));
            foreach (var group in expected.EnumerateObject())
                foreach (var field in group.Value.EnumerateObject())
                {
                    Assert.True(JsonElement.DeepEquals(field.Value, stored.GetProperty(group.Name).GetProperty(field.Name)));
                    Assert.True(JsonElement.DeepEquals(field.Value, written.GetProperty(group.Name).GetProperty(field.Name)));
                }
        }
        finally { folder.Cleanup(); }
    }

    [Fact]
    public async Task LinearCommandDrivesSlideAndSignedRotaryFollowerInArchiveOnly()
    {
        var input = Json("""
            {"name":"Fixture","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Slide","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X","min":0,"max":40,"design":5,"home":5},
              {"id":"Tilt","kind":"rotary","parent":"Slide","direction":[0,1,0],"min":-80,"max":0,
               "drive":{"source":"Slide","ratio":-2,"ratioUnit":"degPerMm"}},
              {"id":"Seat","kind":"tool","parent":"Tilt","number":1},
              {"id":"Fixture","kind":"workpiece","parent":"Base","number":1}
            ],"submachines":[{"id":"Working","toolNode":"Seat","workpieceNode":"Fixture","channel":1,"xAxis":"Slide"}]}
            """);
        var result = Json(await OsdTools.CreateMmaProject(default, input, includeScheme: true, rotaryDriver: true));
        Assert.Equal(1, result.GetProperty("axes").GetInt32());
        var info = Assert.Single(result.GetProperty("rotaryDrivers").EnumerateArray());
        Assert.Equal("Slide", info.GetProperty("slide").GetString());
        var path = result.GetProperty("path").GetString()!;
        using var pack = ZipFile.OpenRead(path);
        using var stream = pack.GetEntry("mechanismDescription_v2.xml")!.Open();
        var graph = XElement.Load(stream);
        var slideGuid = graph.Descendants().Single(e => e.Name.LocalName == "Name" && e.Value == "Slide")
            .Parent!.Elements().Single(e => e.Name.LocalName == "GUID").Value;
        Assert.Equal(slideGuid, graph.Descendants().Single(e => e.Name.LocalName == "XAxisID").Value);
        var parameters = graph.Descendants().Where(n => n.Name.LocalName == "AxisParameters" && n.HasElements).ToArray();
        Assert.Equal([-2d,1d,1d], parameters.Select(p => (double)p.Elements().Single(e => e.Name.LocalName == "Scale")).Order());
        Assert.All(parameters, p => Assert.Equal("X", p.Elements().Single(e => e.Name.LocalName == "Address").Value));
        Assert.All(graph.Descendants().Where(n => n.Name.LocalName == "DesignTimeValue"), e => Assert.Equal(5, (double)e));
        var rebuilt = Json(await OsdTools.RebuildArchiveMechanism(path, result.GetProperty("sha256").GetString()!, default));
        Assert.Single(rebuilt.GetProperty("rotaryDrivers").EnumerateArray());
        var xml = File.ReadAllText(rebuilt.GetProperty("scheme").GetProperty("path").GetString()!);
        Assert.DoesNotContain("McpRotaryDriver", xml);
        Assert.Contains("Slide", xml);
    }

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
        machine.Element("Priority")!.SetAttributeValue("DefaultValue", 11);
        machine.Element("Simulation")!.Element("Simulation_Method")!.SetAttributeValue("DefaultValue", "smSolid");
        foreach (var axis in machine.Element("MachineStateParameters")!.Elements())
            if ((string?)axis.Element("Address")?.Attribute("DefaultValue") is "B1" or "B2")
                axis.Element("Max")!.SetAttributeValue("DefaultValue", "73");
        var folder = StepImageDirectory.CreateKinematicDraft();
        try
        {
            byte[] data = SchemeDigest.SerializeNew(xml);
            folder.Write("edited.xml", data, OsdTools.Hash(data));
            var merged = Json(await OsdTools.MergeArchiveAxisEdits(path, sha, Path.Combine(folder.Path,"edited.xml"),
                OsdTools.Hash(data), ["B1","B2"], default, settings: ["assembly.priority"]));
            Assert.Equal(11, merged.GetProperty("machineSettingChanges").GetProperty("assembly").GetProperty("priority").GetInt32());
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
                graph.Descendants().Single(e => e.Name.LocalName == "SimulationResolution").SetValue("srLow");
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
            var settings = Json(await OsdTools.MergeArchiveAxisEdits(path, sha, Path.Combine(folder.Path,"edited.mma"),
                OsdTools.Hash(edited), [], default, settings: ["simulation.resolution"]));
            Assert.Empty(settings.GetProperty("axisChanges").EnumerateObject());
            Assert.Equal("srLow", settings.GetProperty("machineSettingChanges").GetProperty("simulation").GetProperty("resolution").GetString());
            var changed = File.ReadAllText(settings.GetProperty("scheme").GetProperty("path").GetString()!);
            Assert.Contains("srLow", changed);
            Assert.Contains("smVoxel5d", changed);
            await Assert.ThrowsAsync<McpException>(() => OsdTools.MergeArchiveAxisEdits(path, sha,
                Path.Combine(folder.Path, "edited.mma"), OsdTools.Hash(edited), [], default, settings: ["simulation.method"]));
            await Assert.ThrowsAsync<McpException>(() => OsdTools.MergeArchiveAxisEdits(initialPath, initialHash,
                Path.Combine(folder.Path, "edited.mma"), OsdTools.Hash(edited), ["B2"], default));
        }
        finally { folder.Cleanup(); }
    }
}
