using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicSplitSwissTests
{
    [Fact]
    public void ExportsBothHeadModesWithIndependentBranchesAndExplicitChannelRoles()
    {
        var settings = Json("""
            {"mode":"independent","axes":{"B2":{"min":-45,"max":100}},
             "direct":{"sockets":[{"id":"Front","number":11,"origin":[0,0,20],"holderClass":"TMillToolHolder"}]},
             "reverse":{"sockets":[{"id":"Back","number":11,"origin":[0,0,20],"holderClass":"TLatheCutterHolder"}]}}
            """);
        var independent = Json(OsdTools.GenerateSplitSwissLayout(settings));
        Assert.False(independent.GetProperty("nativeSwissTemplate").GetBoolean());
        Assert.False(independent.GetProperty("camVerified").GetBoolean());
        var definition = independent.GetProperty("definition");
        var tree = KinematicTree.ForPreview(definition);
        var guid = Guid.NewGuid();
        var independentXml = KinematicXml.Build(tree, definition, "MM_" + guid.ToString("N"), guid);
        byte[] serialized = SchemeDigest.SerializeNew(independentXml);
        Assert.True(KinematicEditor.Check(definition, guid, independentXml, serialized) > 0);
        Assert.Equal("Swiss", tree.Group);
        var poses = Poses(tree, "{}");
        var movedDirectly = Poses(tree, """{"B1":90}""");
        var movedInReverse = Poses(tree, """{"B2":-30}""");
        Assert.NotEqual(poses["Front"].World[7], movedDirectly["Front"].World[7]);
        Assert.Equal(poses["Back"].World, movedDirectly["Back"].World);
        Assert.Equal(poses["Front"].World, movedInReverse["Front"].World);
        Assert.NotEqual(poses["Back"].World[7], movedInReverse["Back"].World[7]);
        CheckSetup(independentXml, "Front", 1, "MainSpindle", "AxisZ1", "AxisB1", "AxisC1");
        CheckSetup(independentXml, "Back", 2, "SubSpindle", "AxisZ2", "AxisB2", "AxisC2");
        Assert.Equal("TMillToolHolder", (string?)ById(independentXml, "Front").Attribute("Type"));
        Assert.Equal("TLatheCutterHolder", (string?)ById(independentXml, "Back").Attribute("Type"));

        var manual = Json(OsdTools.GenerateSplitSwissLayout(Json("""{"mode":"manual"}""")));
        var manualTree = KinematicTree.ForPreview(manual.GetProperty("definition"), out var manualXml);
        Assert.DoesNotContain(manualTree.Nodes, node => node.Address is "B1" or "B2");
        var b = Assert.Single(manualTree.Nodes, node => node.Address == "B");
        Assert.Equal("Manual", b.Control);
        Assert.Equal(0d, b.Min);
        Assert.Equal(90d, b.Max);
        Assert.Throws<McpException>(() => Poses(manualTree, """{"B":91}"""));
        var home = Poses(manualTree, "{}");
        var rotated = Poses(manualTree, """{"B":90}""");
        Assert.Equal(home["DirectHeadTool1"].World, rotated["DirectHeadTool1"].World);
        Assert.NotEqual(home["ReverseHeadTool1"].World[7], rotated["ReverseHeadTool1"].World[7]);
        CheckSetup(manualXml, "DirectHeadTool1", 1, "MainSpindle", "AxisZ1", null, null);
        CheckSetup(manualXml, "ReverseHeadTool1", 2, "SubSpindle", "AxisZ2", null, null);
    }

    private static void CheckSetup(XDocument xml, string tool, int channel, string workpiece, string z,
        string? tilt, string? rotary)
    {
        var setup = ById(xml, "Setup_" + tool);
        Assert.Equal(tilt == null ? "SubMachine" : "SubMachine5x", (string?)setup.Attribute("Type"));
        Assert.Equal(tool, Value(setup, "ToolNode"));
        Assert.Equal(workpiece, Value(setup, "WrkNode"));
        Assert.Equal(channel.ToString(), Value(setup, "Channel"));
        Assert.Equal(z, Value(setup, "ZAxisID"));
        Assert.Equal(tilt, Value(setup, "R1AxisID"));
        Assert.Equal(rotary, Value(setup, "R2AxisID"));
    }

    private static XElement ById(XDocument xml, string id) =>
        Assert.Single(xml.Descendants("SCType"), node => (string?)node.Attribute("ID") == id);

    private static string? Value(XElement element, string property) =>
        (string?)element.Element(property)?.Attribute("DefaultValue");

    private static Dictionary<string, KinematicPoses.Pose> Poses(KinematicTree tree, string positions) =>
        KinematicPoses.Solve(tree, Json(positions)).ToDictionary(pose => pose.Node.Id);

    private static JsonElement Json(string source) => JsonSerializer.Deserialize<JsonElement>(source);
}
