using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicAutonomousMachineVariantsTests
{
    private const string Swiss = "Autonomous/SwissConfigured";

    [Theory]
    [InlineData("A", false, false, false)]
    [InlineData("B", true, false, false)]
    [InlineData("C", false, true, false)]
    [InlineData("D", true, true, false)]
    [InlineData("JSL", true, false, true)]
    public void SwissLayoutPreservesDocumentedPhysicalSlideRoles(string layout, bool x2AlongX, bool defaultY2, bool swapFirst)
    {
        foreach (bool includeY2 in new[] { defaultY2, !defaultY2 })
        {
            using var inspected = JsonDocument.Parse(OsdTools.InspectStandardTemplate(Swiss,
                setup: JsonSerializer.SerializeToElement(new { layout, includeY2 })));
            var result = inspected.RootElement;
            Assert.False(result.GetProperty("requiresInstalledDeclarations").GetBoolean());
            var tree = KinematicTree.ForPreview(result.GetProperty("definition"));
            var nodes = tree.Nodes.ToDictionary(node => node.Id);
            Assert.Equal(swapFirst ? "Y1" : "X1", nodes["AxisX1"].Address);
            Assert.Equal(swapFirst ? "X1" : "Y1", nodes["AxisY1"].Address);
            Assert.Equal("AxisY1", nodes["AxisX1"].Parent);
            Assert.Equal(x2AlongX ? new double[] { 1, 0, 0 } : new double[] { 0, 1, 0 }, nodes["AxisX2"].Direction);
            Assert.Equal("AxisX2", nodes["AxisZ2"].Parent);
            Assert.Equal(-1, nodes["AxisC2"].Scale);
            Assert.Equal(includeY2, nodes.ContainsKey("AxisY2"));
            if (includeY2)
                Assert.Equal(defaultY2 ? new double[] { 0, 1, 0 } : new double[] { 1, 0, 0 }, nodes["AxisY2"].Direction);
            Assert.Equal(includeY2 ? "AxisY2" : "Base", nodes["CounterTools"].Parent);
        }
    }

    [Fact]
    public async Task SwissRoutesAndMeasuredHoldersSurviveDraftAndPortableDeclaration()
    {
        using var inspected = JsonDocument.Parse(OsdTools.InspectStandardTemplate(Swiss, name: "Shop Swiss", setup: Data("""
            {
                "layout":"JSL",
                "axes":{"X1":{"max":21}, "B":{"min":0,"max":90,"control":"Manual","origin":[5,0,0]}},
                "toolGroups":{
                    "LatheTools":{"sockets":[{"slot":9,"number":41,"origin":[0,10,0],"rotation":[0,0,0]}]},
                    "MainAxialTools":{"sockets":[{"slot":1,"number":11,"origin":[0,10,0],"rotation":[0,0,0]}]},
                    "SubAxialTools":{"sockets":[{"slot":1,"number":11,"origin":[0,-10,0],"rotation":[180,0,0]}]}
                },
                "overlay": {"toolChange":{"positions":{"X1":20,"B":90},"mode":"DoNotUse"}}
            }
            """)));
        var result = inspected.RootElement;
        var definition = result.GetProperty("draftArguments").GetProperty("definition");
        var tree = KinematicTree.ForPreview(definition);
        var poses = KinematicPoses.Solve(tree, Data("""{"B":90}""")).ToDictionary(pose => pose.Node.Id);
        Assert.Equal(21, poses["AxisY1"].Node.Max);
        Assert.Equal("Manual", poses["AxisB"].Node.Control);
        Assert.Equal(10, poses["LatheToolsTool9"].World[7], 10);
        Assert.Equal(0, poses["MainAxialToolsTool1"].World[7], 10);
        Assert.Equal(10, poses["MainAxialToolsTool1"].World[11], 10);
        Assert.Equal(-10, poses["SubAxialToolsTool1"].World[11], 10);

        using var draft = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(definition, createArchive: true, editorReady: true));
        string path = draft.RootElement.GetProperty("path").GetString()!;
        try
        {
            Assert.False(draft.RootElement.GetProperty("inheritsSwissSubmachines").GetBoolean());
            Assert.True(draft.RootElement.GetProperty("editorRoundTrip").GetProperty("contentHashVerified").GetBoolean());
            CheckRoutes(XDocument.Load(path));
        }
        finally { Directory.Delete(draft.RootElement.GetProperty("folder").GetString()!, recursive: true); }

        var declarations = JsonSerializer.SerializeToElement(new
        {
            schema = "mm.template-declarations/1", entry = "ShopSwiss",
            sources = new[] { new { xml = """
                <SCCollection><SCType ID="ShopSwiss" Type="SwissBase"><ShopSetting Type="Boolean" DefaultValue="True"/></SCType></SCCollection>
                """ } }
        });
        using var compiled = JsonDocument.Parse(await OsdTools.CompileTemplateDeclarations(declarations,
            JsonSerializer.SerializeToElement(new { selection = Swiss, id = "SwissBase", parentProfile = result.GetProperty("templateProfile") })));
        var manifest = compiled.RootElement.GetProperty("sourceTemplate").GetProperty("declarations");
        var replay = await KinematicStandard.ExpandDeclarations(manifest, default);
        CheckRoutes(replay);
        Assert.Equal("True", Field(replay.Root!.Element("SCType")!, "ShopSetting"));
    }

    [Theory]
    [InlineData("""{"axes":{"B":{"max":90}}}""", ".origin")]
    [InlineData("""{"includeY2":false,"axes":{"Y2":{}}}""", "setup.includeY2")]
    [InlineData("""{"toolGroups":{"SubTools":{"sockets":[{"slot":6,"number":1}]}}}""", ".slot")]
    [InlineData("""{"toolGroups":{"CounterTools":{"sockets":[{"slot":1,"number":1,"origin":[0,0,0]}]}}}""", "origin and rotation")]
    public void SwissRejectsInconsistentAxesAndIncompleteOrOutOfRangeSockets(string setup, string error)
    {
        Assert.Contains(error, Assert.Throws<McpException>(() => OsdTools.InspectStandardTemplate(Swiss, setup: Data(setup))).Message);
    }

    [Fact]
    public async Task TwoAxisWireKeepsBothGuidesFixedAndWritesAnXYDraft()
    {
        using var inspected = JsonDocument.Parse(OsdTools.InspectStandardTemplate("Autonomous/WireEDM/XY"));
        var explicitTree = KinematicTree.ForPreview(inspected.RootElement.GetProperty("definition"));
        Assert.Equal(new[] { "X", "Y" }, explicitTree.Nodes.Where(n => n.IsMotion).Select(n => n.Address));
        Assert.Equal("Base", explicitTree.Nodes.Single(n => n.Id == "UpperGuide").Parent);

        using var generated = JsonDocument.Parse(await OsdTools.GenerateWireEdmGeometry("XY Wire", axisCount: 2,
            dimensions: Data("""{"workpieceThickness":12}"""), positions: Data("""{"X":15,"Y":-9}""")));
        var result = generated.RootElement;
        try
        {
            Assert.Equal(2, result.GetProperty("axisCount").GetInt32());
            var wire = result.GetProperty("wire");
            Assert.Equal(0, wire.GetProperty("tiltDegFromPositiveZ").GetDouble());
            var section = wire.GetProperty("workpieceSection");
            Assert.Equal(new double[] { -15, 9, 0 }, Point(section, "lowerInWorkpiece"));
            Assert.Equal(new double[] { -15, 9, 12 }, Point(section, "upperInWorkpiece"));
            Assert.Equal(0, section.GetProperty("offsetMm").GetDouble());
            using var draft = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(result.GetProperty("draftArguments").GetProperty("definition"), editorReady: true));
            try
            {
                var xml = XDocument.Load(draft.RootElement.GetProperty("path").GetString()!);
                Assert.Equal(new[] { "X", "Y" }, xml.Descendants("Address").Select(e => (string?)e.Attribute("DefaultValue")));
                Assert.Equal(4, xml.Descendants("ImageFile").Count());
                Assert.Contains(xml.Descendants("Wire"), e => (string?)e.Attribute("DefaultValue") == "True");
            }
            finally { Directory.Delete(draft.RootElement.GetProperty("folder").GetString()!, recursive: true); }
        }
        finally { Directory.Delete(result.GetProperty("folder").GetString()!, recursive: true); }

        await Assert.ThrowsAsync<McpException>(() => OsdTools.GenerateWireEdmGeometry("XY", axisCount: 2, axes: Data("""{"U":{}}""")));
        await Assert.ThrowsAsync<McpException>(() => OsdTools.GenerateWireEdmGeometry("XY", axisCount: 2, positions: Data("""{"V":1}""")));
    }

    private static double[] Point(JsonElement element, string key) =>
        element.GetProperty(key).EnumerateArray().Select(value => value.GetDouble()).ToArray();

    private static void CheckRoutes(XDocument xml)
    {
        var routes = xml.Descendants("SubMachinesList").Single().Elements("SCType").ToDictionary(e => (string)e.Attribute("ID")!);
        Assert.Equal(new[] { "MainSub", "AxialMain", "TakeoverSub", "CounterSub", "AxialSub" }, routes.Keys);
        Assert.Equal("0", Field(routes["MainSub"], "Channel"));
        Assert.Equal("1", Field(routes["AxialSub"], "Channel"));
        Assert.Equal("AxisY1", Field(routes["AxialSub"], "XAxisID"));
        Assert.Equal("SubSpindle", Field(routes["TakeoverSub"], "ToolNode"));
        Assert.Equal("MainSpindle", Field(routes["TakeoverSub"], "WrkNode"));
    }

    private static string? Field(XElement element, string name) => (string?)element.Element(name)?.Attribute("DefaultValue");

    private static JsonElement Data(string json) => JsonSerializer.Deserialize<JsonElement>(json);
}
