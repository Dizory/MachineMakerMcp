using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicAuthoringTests
{
    [Fact]
    public async Task AuthorsSwissFromParametersAndPreviewsItsInheritedFramesOverStdio()
    {
        using var sample = typeof(KinematicAuthoringTests).Assembly.GetManifestResourceStream("kinematics.swiss-native.json")!;
        var definition = JsonNode.Parse(sample)!;
        await SwissNativeServer.Run(async call =>
        {
            var args = new JsonObject { ["definition"] = definition };
            var preview = await call("preview_machine_kinematics", args);
            var tilt = preview["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "AxisB")!;
            Assert.Equal("AxisX1", (string?)tilt["parent"]);
            Assert.Equal(0.5, (double)tilt["worldMatrix"]![4]!, 10);
            Assert.Equal(12.5, (double)tilt["worldMatrix"]![3]!);
            Assert.Equal("swissAxisFrames", (string?)preview["scope"]);
            var draft = await call("create_kinematic_draft", args);
            Assert.True((bool)draft["inheritsSwissSubmachines"]!);
            var machine = OsdTools.ReadSwissMachine(File.ReadAllBytes((string)draft["path"]!), "invalid");
            Assert.All(OsdTools.ReadSwissAxisParameters(machine, standalone: true), a => Assert.Equal("ok", a.Status));
            var dimensions = machine.Element("MachineDimensions")!;
            Assert.Equal("7", (string?)dimensions.Element("LatheTools")!.Element("Tool1")!.Element("N")!.Attribute("DefaultValue"));
            var tools = dimensions.Element("AxialTools")!;
            Assert.Equal("11", (string?)tools.Element("Tool1")!.Element("N")!.Attribute("DefaultValue"));
            Assert.Equal("False", (string?)tools.Element("Tool2")!.Element("Enabled")!.Attribute("DefaultValue"));
            Assert.Equal("X1(0) Z1(-100) Z2(0)", (string?)machine.Element("ToolChangeMachineState")!.Attribute("DefaultValue"));
            Assert.Null(machine.Element("SubMachinesList"));
        });
    }

    [Fact]
    public void WritesTurretStationsAndFiveAxisReferencesWithOffsetBelowTilt()
    {
        var definition = JsonSerializer.Deserialize<JsonElement>("""
            {"name":"Fixture","group":"MillTurn","machineDimensions":{"Reach":20},"nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Slide","kind":"linear","parent":"Base","address":"X","min":0,"max":100,
               "direction":[1,0,0],"order":7,"rapidFeed":8000,"priority":-2},
              {"id":"Tilt","kind":"rotary","parent":"Slide","address":"A","direction":[1,0,0],"min":-90,"max":90},
              {"id":"Head","kind":"rotary","parent":"Tilt","address":"T","direction":[0,0,1],"stations":12,
               "origin":["[MachineDimensions.Reach]",0,0]},
              {"id":"Cut","parent":"Head","kind":"tool","holderClass":"TLatheCutterHolder","number":8,
               "channel":0,"toolAxis":"Head","toolAxisValue":3,"xAxis":"Slide","origin":[10,0,0]},
              {"id":"Spin","kind":"rotary","parent":"Base","address":"C","direction":[0,0,1],"unlimited":true},
              {"id":"Part","kind":"workpiece","parent":"Spin","number":1,"spindleAxis":"Spin","defaultClampId":2}],
             "submachines":[{"type":"SubMachine5x","id":"Setup","channel":0,"toolNode":"Cut","workpieceNode":"Part",
                 "r1Axis":"Tilt","r2Axis":"Spin","originG54":[0,2,3],"inverseAutoLcs":true}],
             "toolChange":{"positions":{"T":3,"X":50},"mode":"Auto","outputMode":"Machine"}}
            """);
        var tree = KinematicTree.Parse(definition);
        var doc = KinematicXml.Build(tree, definition, "Draft", Guid.Empty);
        XElement Node(string id) => doc.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == id);
        string? Value(XElement node, string key) => (string?)node.Element(key)?.Attribute("DefaultValue");
        Assert.Equal("30", Value(Node("Head"), "Scale"));
        Assert.Equal("Indexed", Value(Node("HeadPos"), "AxisControl"));
        Assert.Equal("3", Value(Node("Cut"), "ToolAxisValue"));
        Assert.Equal("8", Value(Node("Cut"), "ToolNumber"));
        Assert.Equal("7", Value(Node("SlidePos"), "Order"));
        Assert.Equal("Tilt", Value(Node("Setup"), "R1AxisID"));
        Assert.Equal("Spin", Value(Node("Setup"), "R2AxisID"));
        Assert.Equal("2", Value(Node("Setup").Element("OriginG54")!.Element("Translation")!, "Y"));
        Assert.Same(Node("HeadOriginFrame"), Node("Head").Parent);
        var pose = KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(new { T = 3 })).Single(p => p.Node.Id == "Cut");
        Assert.Equal(10, pose.World[7], 10);
        Assert.Throws<McpException>(() => KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(new { T = 1.5 })).ToArray());
        var invalid = JsonNode.Parse(definition.GetRawText())!;
        invalid["toolChange"]!["positions"]!["X"] = 101;
        var error = Assert.Throws<McpException>(() => OsdTools.PreviewMachineKinematics(invalid.Deserialize<JsonElement>()));
        Assert.Contains("KINEMATIC_TOOL_CHANGE_RANGE", error.Message);
    }
}
