using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicExtensionsTests
{
    [Fact]
    public void WritesParametricHolderWithExternalSpindleAndSignedTravel()
    {
        var definition = JsonSerializer.Deserialize<JsonElement>("""
            {"name":"Fixture","machineDimensions":{"Zero":0},"nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Slide","kind":"linear","parent":"Base","address":"X","direction":[1,0,0],
               "min":0,"max":40,"home":2,"design":-1,"scale":-1},
              {"id":"Spin","kind":"rotary","parent":"Base","address":"C","direction":[0,0,1],
               "unlimited":true,"parameterId":"RotaryPosition"},
              {"id":"Part","parent":"Slide","kind":"workpiece","number":1,"spindleAxis":"Spin","externalSpindle":true},
              {"id":"Lathe","parent":"Slide","kind":"tool","holderClass":"TLatheCutterHolder",
               "toolAxis":"Base","origin":[0,0,"[MachineDimensions.Zero]"]},
              {"id":"Mill","parent":"Slide","kind":"tool","holderClass":"TMillToolHolder","number":2}]}
            """);
        var tree = KinematicTree.Parse(definition);
        var xml = KinematicXml.Build(tree, definition, "Draft", Guid.Empty);
        XElement Node(string id) => xml.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == id);
        Assert.Null(Node("RotaryPosition").Element("Min"));
        Assert.Equal("RotaryPosition", (string?)Node("Part").Element("SpindleParamID")!.Attribute("DefaultValue"));
        Assert.Equal("Schema", (string?)Node("Lathe").Element("ToolAxisID")!.Attribute("DefaultValue"));
        Assert.Null(Node("Lathe").Element("ToolNumber"));
        Assert.Null(Node("Mill").Element("SupportedToolTypes"));
        Assert.Equal("[MachineDimensions.Zero]", (string?)Node("Lathe").Descendants("SCType").Single().Attribute("DefaultValue"));
        var result = JsonSerializer.SerializeToElement(KinematicPoses.Preview(tree, null));
        Assert.Equal(-3, result.GetProperty("nodes")[1].GetProperty("displacement").GetDouble());
    }

    private static JsonElement Pairs(string pairs) => JsonSerializer.Deserialize<JsonElement>("""
        {"name":"Fixture","nodes":[{"id":"Base","kind":"base"},
          {"id":"GroupA","parent":"Base","kind":"fixed"},
          {"id":"PartA","parent":"GroupA","kind":"fixed","image":{"path":"a.osd","sha256":"HASH"}},
          {"id":"PartB","parent":"Base","kind":"fixed","image":{"path":"b.osd","sha256":"HASH"}}],
          "collisionPairs":ROWS}
        """.Replace("HASH", new string('a',64)).Replace("ROWS", pairs));

    [Fact]
    public void ExplicitlyExcludesOnlyTheRequestedSubtree()
    {
        var definition = Pairs("""[{"node1":"GroupA","node2":"PartB","withChildren1":true}]""");
        var doc = KinematicXml.Build(KinematicTree.Parse(definition), definition, "Draft", Guid.Empty);
        Assert.Equal(["True","False"], doc.Descendants("WithChildren").Select(e => e.Value));
        Assert.Single(KinematicCollisions.Inspect(doc));
    }

    [Theory]
    [InlineData("""[{"node1":"GroupA","node2":"PartB"}]""", "NO_MODEL")]
    [InlineData("""[{"node1":"PartA","node2":"PartA"}]""", "SAME_NODE")]
    [InlineData("""[{"node1":"PartA","node2":"PartB"},{"node1":"PartB","node2":"PartA"}]""", "DUPLICATE")]
    [InlineData("""[{"node1":"Bad","node2":"PartB"}]""", "UNKNOWN")]
    public void RejectsInvalidExclusions(string rows, string error)
    {
        var ex = Assert.Throws<McpException>(() => OsdTools.PreviewMachineKinematics(Pairs(rows)));
        Assert.Contains(error, ex.Message);
    }

    [Fact]
    public async Task TemplatePreservesSelectorsAndInheritedExclusionsWhileOverridingAnAxis()
    {
        var folder = Directory.CreateTempSubdirectory("mm-template-test-");
        string path = Path.Combine(folder.FullName, "sample.xml");
        string? output = null;
        try
        {
            await File.WriteAllTextAsync(path, """
                <SCCollection ID="original">
                  <SCType ID="Choice" Type="TMachineNode"/>
                  <SCType ID="Sample" Type="SwissLathe2ChannelTemplate" Enabled="True">
                    <Name DefaultValue="Sample"/><GUID DefaultValue="old"/>
                    <Schema><MainSpindle/><Selector DefaultValue="Choice"/></Schema>
                    <MachineStateParameters><AxisZPos><Min DefaultValue="0"/><Max DefaultValue="10"/></AxisZPos><AxisBPos/></MachineStateParameters>
                    <Simulation><CDIgnoreList><SCArray><CollisionPair>
                      <Node1><NodeID>MainSpindle</NodeID><WithChildren>True</WithChildren></Node1>
                      <Node2><NodeID>Schema</NodeID><WithChildren>False</WithChildren></Node2>
                    </CollisionPair></SCArray></CDIgnoreList></Simulation>
                  </SCType>
                </SCCollection>
                """);
            string sha256 = OsdTools.Hash(File.ReadAllBytes(path));
            JsonElement Definition(int home) => JsonSerializer.SerializeToElement(new
            {
                name = "New", template = new { path, sha256 }, images = new { }, axes = new[] { new { id = "AxisZPos", home } }
            });
            var result = JsonSerializer.Deserialize<JsonElement>(await OsdTools.CreateKinematicDraft(Definition(5)));
            output = result.GetProperty("folder").GetString();
            var doc = XDocument.Load(result.GetProperty("path").GetString()!);
            Assert.Equal("Choice", (string?)doc.Descendants("Selector").Single().Attribute("DefaultValue"));
            Assert.Equal("5", (string?)doc.Descendants("InitialValue").Single().Attribute("DefaultValue"));
            Assert.True(result.GetProperty("collisionPairs")[0].GetProperty("withChildren1").GetBoolean());
            Assert.Equal(1, result.GetProperty("axes").GetInt32());
            Assert.False(doc.Descendants("AxisBPos").Single().HasElements);
            await Assert.ThrowsAsync<McpException>(() => OsdTools.CreateKinematicDraft(Definition(11)));
            Assert.Equal(sha256, OsdTools.Hash(File.ReadAllBytes(path)));
        }
        finally
        {
            folder.Delete(true);
            if (output != null) Directory.Delete(output, true);
        }
    }
}
