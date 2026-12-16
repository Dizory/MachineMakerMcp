using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;
using Xunit.Abstractions;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveEditorRoundTripTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ParametricOriginAndLocalOsdFollowEditedRotaryFrame()
    {
        var fixture = StepImageDirectory.CreateKinematicDraft();
        try
        {
            var mesh = new KinematicSolidMesh();
            mesh.Box([0,0,0],[20,10,5]);
            double[] localPose = [1,0,0,1, 0,1,0,2, 0,0,1,3, 0,0,0,1];
            byte[] image = OsdRigid.SetPose(mesh.Encode([.2,.5,.8], default), localPose, default);
            string imageSha = OsdTools.Hash(image);
            fixture.Write("tilt.osd", image, imageSha);
            var authored = Result("""
                {"name":"Parametric tilt", "machineDimensions":{"Gap":40}, "nodes":[
                   {"id":"Base", "kind":"base"},
                   {"id":"Tilt", "kind":"rotary", "address":"B", "parent":"Base", "direction":[1,0,0], "min":-90, "max":90},
                   {"id":"Gauge", "kind":"fixed", "parent":"Tilt", "origin":["[MachineDimensions.Gap]",10,25], "originOffset":[2,3,4]}]}
                """);
            authored["nodes"]![1]!["image"] = new JsonObject { ["path"] = Path.Combine(fixture.Path,"tilt.osd"), ["sha256"] = imageSha };
            var original = Result(await OsdTools.CreateMmaProject(default, JsonSerializer.SerializeToElement(authored),
                includeScheme: true, generateCh: true));
            var originalPath = Text(original,"path");
            var originalSha = Text(original,"sha256");
            var editor = Result(await OsdTools.PrepareArchiveEditorRoundtrip(originalPath, originalSha, default));
            var merge = editor["mergeArguments"]!;
            var doc = XDocument.Load(Text(editor["editorXml"]!, "path"));
            doc.Root!.Elements("SCType").Where(e => Id(e) == SchemeDigest.Id).Remove();
            var machine = doc.Root!.Elements("SCType").Single(e => e.Element("Schema") != null);
            var schema = machine.Element("Schema")!;
            var axis = Node(schema, "Tilt");
            double[] reoriented = [0,0,1,0, 1,0,0,0, 0,1,0,0, 0,0,0,1];
            var euler = KinematicSolveBake.Euler(reoriented);
            axis.Element("Matrix")!.ReplaceNodes(Transform("T1", "TRotateX", euler[0]),
                Transform("T2", "TRotateY", euler[1]), Transform("T3", "TRotateZ", euler[2]));
            var gauge = Node(schema, "Gauge");
            Assert.Equal("GaugeOriginFrame", Id(gauge.Parent!));
            gauge.Element("Matrix")!.ReplaceNodes(Transform("T1", "TTranslateX", 47),
                Transform("T2", "TTranslateY", 33), Transform("T3", "TTranslateZ", 29));
            Node(machine, "Gap").Remove();
            byte[] xml = SchemeDigest.SerializeNew(doc);
            string editedPath = Path.Combine(fixture.Path, "editor-save.xml");
            fixture.Write("editor-save.xml", xml, OsdTools.Hash(xml));

            var result = Result(await OsdTools.MergeArchiveEditorRoundtrip(originalPath, originalSha, Text(merge,"sessionPath"),
                Text(merge,"sessionSha256"), editedPath, OsdTools.Hash(xml), default));
            var restored = Result(await OsdTools.ReopenArchiveDefinition(Text(result,"path"), Text(result,"sha256"), default));
            var definition = restored["definition"]!;
            var updatedGauge = definition["nodes"]!.AsArray().Single(n => Text(n!, "id") == "Gauge")!;
            Assert.Equal("[MachineDimensions.Gap]", updatedGauge["origin"]![0]!.GetValue<string>());
            Assert.Equal(-32, updatedGauge["origin"]![1]!.GetValue<double>(), 8);
            Assert.Equal(29, updatedGauge["origin"]![2]!.GetValue<double>(), 8);
            AssertNearly([7,3,4], updatedGauge["originOffset"]!.Deserialize<double[]>()!);
            Assert.Equal(40, definition["machineDimensions"]!["Gap"]!.GetValue<double>());
            AssertNearly([47,-29,33], GaugePosition(definition));
            definition["machineDimensions"]!["Gap"] = 50;
            AssertNearly([57,-29,33], GaugePosition(definition));

            var recoveredImage = definition["nodes"]!.AsArray().Single(n => Text(n!, "id") == "Tilt")!["image"]!;
            byte[] recovered = File.ReadAllBytes(Text(recoveredImage,"path"));
            var posed = OsdExchange.Read(recovered, default, out _).matrixRowMajor;
            double[] rotationX = [1,0,0,0, 0,0,-1,0, 0,1,0,0, 0,0,0,1];
            AssertNearly(KinematicPoses.Multiply(rotationX,localPose), posed);
            Assert.Equal(Text(recoveredImage,"sha256"), OsdTools.Hash(recovered));

            using var archive = ZipFile.OpenRead(Text(result,"path"));
            byte[] localOsd = AssetBytes(archive,".osd"), rebuiltHull = AssetBytes(archive,".ch");
            Assert.Equal(ChWorker.Generate(localOsd, 2, default).Data, rebuiltHull);
            using var originalArchive = ZipFile.OpenRead(originalPath);
            Assert.NotEqual(OsdTools.Hash(AssetBytes(originalArchive,".ch")), OsdTools.Hash(rebuiltHull));
        }
        finally { fixture.Cleanup(); }

        static double[] GaugePosition(JsonNode definition) => KinematicTree.ForPreview(JsonSerializer.SerializeToElement(definition))
            .Nodes.Single(n => n.Id == "Gauge").Origin;

        static void AssertNearly(double[] expected, double[] actual)
        {
            Assert.Equal(expected.Length, actual.Length);
            foreach (var (a,b) in expected.Zip(actual)) Assert.Equal(a, b, 8);
        }

        static byte[] AssetBytes(ZipArchive zip, string extension)
        {
            using var stream = zip.Entries.Single(e => e.FullName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)).Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WholeSwissTreeFromXmlKeepsBothAxesAndSpecializedChannels(bool mechanism)
    {
        var authored = JsonNode.Parse(OsdTools.GenerateSplitSwissLayout())!["definition"]!.DeepClone();
        authored["nodes"]!.AsArray().Add(JsonNode.Parse("""
            {"id":"SecondMount","kind":"fixed","parent":"SplitHead","origin":[12,0,30]}
            """));
        authored["nodes"]!.AsArray().Single(n => Text(n!, "id") == "AxisB2")!["parameterId"] = "SecondSwivelPosition";
        authored["machineSettings"] = JsonNode.Parse("""
            {"arcs":{"enabled":true},"simulation":{"method":"smVoxel5d"}}
            """);
        var definition = JsonSerializer.SerializeToElement(authored);
        var library = Result(await OsdTools.CreateMmmMechanism(definition, default, includeScheme: true, splitSwissGraph: true));
        double[] placement = [0,-1,0,125, 1,0,0,15, 0,0,1,-20, 0,0,0,1];
        var original = mechanism ? library : Result(await OsdTools.CreateMmaProject(default, name: "Placed Swiss fixture",
            mechanisms: JsonSerializer.SerializeToElement(new[] { new { path = Text(library,"path"), sha256 = Text(library,"sha256"), placement } })));
        string originalPath = Text(original,"path"), originalSha = Text(original,"sha256");
        var editor = Result(await OsdTools.PrepareArchiveEditorRoundtrip(originalPath, originalSha, default));
        Assert.Equal("LatheMillingMachineBuilding", Text(editor["editorProject"]!,"mode"));
        var merge = editor["mergeArguments"]!;
        var xmlPath = Text(editor["editorXml"]!, "path");
        output.WriteLine(editor.ToJsonString());

        string editedPath = Path.Combine(Path.GetDirectoryName(xmlPath)!, "editor-save.xml");
        var doc = XDocument.Load(xmlPath);
        var root = doc.Root!.Elements("SCType").Single(e => e.Element("Schema") != null);
        string Save()
        {
            doc.Root!.Elements("SCType").Where(e => Id(e) == SchemeDigest.Id).Remove();
            byte[] xml = SchemeDigest.SerializeNew(doc);
            File.WriteAllBytes(editedPath, xml);
            return OsdTools.Hash(xml);
        }
        Task<string> Return(string sha, string[]? settings = null, Dictionary<string,string>? aliases = null, string[]? markers = null) =>
            OsdTools.MergeArchiveEditorRoundtrip(originalPath, originalSha, Text(merge,"sessionPath"), Text(merge,"sessionSha256"),
                editedPath, sha, default, settings, aliases, rotaryMarkerFrames: markers);

        Assert.Equal("noChanges", Text(Result(await Return(Save())),"status"));
        var schema = root.Element("Schema")!;
        root.Element("SubMachinesList")!.Remove();
        root.Element("Group")!.SetAttributeValue("DefaultValue", "Milling");
        Node(schema,"MechanismGuid").SetAttributeValue("DefaultValue", Guid.NewGuid().ToString("D"));
        var b2 = Node(schema, "AxisB2");
        b2.Remove();
        b2.SetAttributeValue("ID", "AxisB2SaveId");
        b2.Element("ParameterName")!.SetAttributeValue("DefaultValue", "AxisB2Pos");
        var mount = Node(schema,"SecondMount");
        mount.SetAttributeValue("ID", "MountEditor");
        mount.Add(b2);
        b2.Element("Matrix")!.Add(new XElement("SCType", new XAttribute("ID", "AdditionalX"),
            new XAttribute("Type", "TTranslateX"), new XAttribute("DefaultValue", "2.5")));
        Node(root.Element("MachineStateParameters")!,"AxisB1Pos").Element("Min")!.SetAttributeValue("DefaultValue", "-80");
        var b2State = Node(root.Element("MachineStateParameters")!,"SecondSwivelPosition");
        b2State.SetAttributeValue("ID", "AxisB2Pos");
        b2State.Element("Max")!.SetAttributeValue("DefaultValue", "68");
        var tool = Node(b2,"ReverseHeadTool1");
        tool.Element("ToolNumber")!.SetAttributeValue("DefaultValue", "42");
        var (_, field) = AssemblyArchive.SelectedSetting("arcs.enabled");
        var arc = field.XmlPath.Split('/').Aggregate(root, (p, key) =>
            p.Elements().Single(e => (string?)e.Attribute("ID") == key || e.Name.LocalName == key));
        arc.SetAttributeValue("DefaultValue", "False");

        string editSha = Save();
        var missingAlias = await Assert.ThrowsAsync<McpException>(() => Return(editSha));
        Assert.Contains("NODE_ID: SecondMount", missingAlias.Message);
        var result = Result(await Return(editSha, ["arcs.enabled"], new() { ["SecondMount"] = "MountEditor" }));
        Assert.Equal("merged", Text(result,"status"));
        Assert.Equal(mechanism ? ".mmm" : ".mma", Path.GetExtension(Text(result, "path")));
        var reopened = Result(await OsdTools.ReopenArchiveDefinition(Text(result,"path"), Text(result,"sha256"), default));
        Assert.True(reopened["splitSwissGraph"]!.GetValue<bool>());
        var updated = reopened["definition"]!;
        var byId = updated["nodes"]!.AsArray().ToDictionary(n => Text(n!,"id"));
        Assert.Equal("DirectHead",Text(byId["AxisB1"]!,"parent"));
        Assert.Equal(-80,byId["AxisB1"]!["min"]!.GetValue<double>());
        Assert.Equal("SecondMount",Text(byId["AxisB2"]!,"parent"));
        Assert.Equal(2.5,byId["AxisB2"]!["origin"]![0]!.GetValue<double>());
        Assert.Equal(68,byId["AxisB2"]!["max"]!.GetValue<double>());
        Assert.Equal("SecondSwivelPosition",Text(byId["AxisB2"]!,"parameterId"));
        Assert.Equal(42,byId["ReverseHeadTool1"]!["number"]!.GetValue<int>());
        Assert.False(updated["machineSettings"]!["arcs"]!["enabled"]!.GetValue<bool>());
        Assert.Equal("smVoxel5d",Text(updated["machineSettings"]!["simulation"]!,"method"));
        Assert.True(JsonNode.DeepEquals(authored["submachines"],updated["submachines"]));
        if (!mechanism) AssertArchivePlacement(Text(result, "path"), placement);

        root.Element("GUID")!.SetAttributeValue("DefaultValue", Guid.NewGuid().ToString("B"));
        var wrong = await Assert.ThrowsAsync<McpException>(() => Return(Save()));
        Assert.Contains("EDITOR_ROUNDTRIP_IDENTITY", wrong.Message);

        // MM19 writes the edited center in the marker frame. In this example
        // ReverseHead is already translated by Y25 and rotated about X by 180 degrees.
        doc = XDocument.Load(xmlPath);
        root = doc.Root!.Elements("SCType").Single(e => e.Element("Schema") != null);
        schema = root.Element("Schema")!;
        schema.Add(new XElement("SCType", new XAttribute("ID", "FloorNode"), new XAttribute("Type", "TMachineNode"),
            new XAttribute("IsFloor", "True")));
        Node(schema,"AxisB2").Element("Matrix")!.ReplaceNodes(
            Transform("T1", "TRotateY", -90), Transform("T2", "TRotateZ", 180), Transform("T3", "TTranslateY", 32));
        b2State = Node(root.Element("MachineStateParameters")!,"SecondSwivelPosition");
        b2State.Element("Min")!.SetAttributeValue("DefaultValue", "0");
        b2State.Element("Max")!.SetAttributeValue("DefaultValue", "73");
        Node(root.Element("MachineStateParameters")!,"AxisZ1Pos").Element("Order")!.SetAttributeValue("DefaultValue", "4");

        string markerSha = Save();
        var literal = Result(await Return(markerSha));
        Assert.Equal(32,literal["nodeChanges"]!["AxisB2"]!["origin"]![1]!.GetValue<double>());
        Assert.NotNull(literal["nodeChanges"]!["ReverseHeadTool1"]!["rotation"]);
        var markerResult = Result(await Return(markerSha, markers: ["AxisB2"]));
        var markerChanges = markerResult["nodeChanges"]!.AsObject();
        Assert.Equal("AxisB2",Assert.Single(markerChanges).Key);
        Assert.Equal(-7,markerChanges["AxisB2"]!["origin"]![1]!.GetValue<double>());
        Assert.Equal(0,markerChanges["AxisB2"]!["min"]!.GetValue<double>());
        Assert.Equal(73,markerChanges["AxisB2"]!["max"]!.GetValue<double>());
    }

    private static JsonObject Result(string text) => JsonNode.Parse(text)!.AsObject();
    private static string Text(JsonNode node, string key) => node[key]!.GetValue<string>();
    private static string? Id(XElement e) => (string?)e.Attribute("ID");
    private static XElement Node(XElement root, string id) => root.Descendants("SCType").Single(e => Id(e) == id);
    private static XElement Transform(string id, string type, double value) => new("SCType",
        new XAttribute("ID",id), new XAttribute("Type",type), new XAttribute("DefaultValue",value));

    private static void AssertArchivePlacement(string path, double[] expected)
    {
        using var zip = ZipFile.OpenRead(path);
        using var stream = zip.GetEntry("mechanismDescription_v2.xml")!.Open();
        var root = XElement.Load(stream);
        XNamespace references = "http://schemas.microsoft.com/2003/10/Serialization/";
        var ids = root.DescendantsAndSelf().Where(e => e.Attribute(references + "Id") != null)
            .ToDictionary(e => e.Attribute(references + "Id")!.Value);
        XElement Resolve(XElement e) => e.Attribute(references + "Ref") is { } r ? ids[r.Value] : e;
        XElement Field(XElement e, string key) => Resolve(e.Elements().Single(c => c.Name.LocalName == key));
        var owner = Resolve(Field(root, "Mechanisms").Elements().Single());
        var baseNode = Resolve(Field(owner, "Nodes").Elements().First());
        var matrix = Field(Field(baseNode, "Location"), "Matrix");
        Assert.Equal("Placed Swiss fixture", Field(root, "Name").Value);
        Assert.Equal(expected, Enumerable.Range(0, 16).Select(i => (double)Field(matrix, $"m{i / 4}{i % 4}")).ToArray());
    }
}
