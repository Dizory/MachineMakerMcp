using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicRobotBaseAndSpecTests
{
    [Theory]
    [InlineData("Robot4Axes", 4)]
    [InlineData("Robot5Axes", 5)]
    public async Task ExportsTheRequestedAbstractTopologyAsAnExplicitDraft(string robotClass, int count)
    {
        var spec = JsonSerializer.SerializeToElement(new
        {
            name = "Synthetic robot", @class = robotClass,
            joints = Enumerable.Range(0, count).Select(i => new
            {
                axis = new { point = new[] { i * 10, 0, 0 }, direction = new[] { 0, 0, -2 } },
                min = -90, max = 90, home = 10, designTime = 10
            }).ToArray(),
            flange = new { point = new[] { count * 10, 0, 0 } }
        });
        var native = JsonSerializer.SerializeToElement(new
        {
            name = "Synthetic robot", @class = robotClass, joints = spec.GetProperty("joints")
        });
        Assert.StartsWith("ROBOT_SPEC_ABSTRACT_CLASS", Assert.Throws<McpException>(() => OsdTools.CreateRobotSpec(native)).Message);
        using var output = JsonDocument.Parse(OsdTools.CreateRobotSpec(spec, outputFormat: "explicitTree"));
        Assert.False(output.RootElement.GetProperty("nativeGenericRobotSpec").GetBoolean());
        var tree = output.RootElement.GetProperty("draftArguments").GetProperty("definition");
        Assert.Equal(count, tree.GetProperty("nodes").EnumerateArray().Count(node => node.GetProperty("kind").GetString() == "rotary"));
        using var draft = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(tree));
        string folder = draft.RootElement.GetProperty("folder").GetString()!;
        try
        {
            var file = Directory.EnumerateFiles(folder, "*.xml").Single();
            var machine = System.Xml.Linq.XDocument.Load(file);
            Assert.Equal(count, machine.Descendants("AxisType").Count(axis => (string?)axis.Attribute("DefaultValue") == "Rotary"));
        }
        finally
        {
            foreach (string local in Directory.EnumerateFiles(folder, "*.xml")) File.Delete(local);
            Directory.Delete(folder);
        }
    }

    [Theory]
    [InlineData("Robot4Axes", 4)]
    [InlineData("Robot5Axes", 5)]
    [InlineData("Robot6AxesHeavyDuty", 6)]
    public void ExplicitExchangeRebuildsTheLayoutAndControllerMapping(string robotClass, int count)
    {
        var specification = new System.Text.Json.Nodes.JsonObject
        {
            ["name"] = "Exchange fixture",
            ["class"] = robotClass,
            ["controllerProfile"] = System.Text.Json.Nodes.JsonNode.Parse("""
                {"controller":"Measured panel","mapping":[{"address":"A1","command":"J1","scale":-1}]}
                """)
        };
        var flange = JsonSerializer.SerializeToNode(new { point = new[] { 70, 0, 0 } });
        if (count == 6)
        {
            specification["setup"] = JsonSerializer.SerializeToNode(new
            {
                joints = Enumerable.Range(0, count).Select(i => new
                {
                    point = new[] { i * 10, 0, 0 }, direction = new[] { 0, 0, 1 }, min = -90, max = 90
                }),
                flange,
                links = new { joint21 = new { point = new[] { 15, 5, 0 } }, joint22 = new { point = new[] { 20, 5, 0 } } }
            });
        }
        else
        {
            specification["joints"] = JsonSerializer.SerializeToNode(Enumerable.Range(0, count).Select(i => new
            {
                axis = new { point = new[] { i * 10, 0, 0 }, direction = new[] { 0, 0, 1 } },
                kind = i == count - 1 ? "linear" : "rotary", min = -90, max = 90
            }));
            specification["flange"] = flange;
        }

        using var created = JsonDocument.Parse(OsdTools.CreateRobotSpec(JsonSerializer.SerializeToElement(specification),
            outputFormat: "explicitTree", writeExchangeFile: true));
        string path = created.RootElement.GetProperty("path").GetString()!;
        try
        {
            using var file = JsonDocument.Parse(File.ReadAllBytes(path));
            using var replayed = JsonDocument.Parse(OsdTools.CreateRobotSpec(file.RootElement, outputFormat: "explicitTree"));
            var output = replayed.RootElement;
            Assert.True(JsonElement.DeepEquals(created.RootElement.GetProperty("draftArguments"), output.GetProperty("draftArguments")));
            Assert.False(output.GetProperty("nativeGenericRobotSpec").GetBoolean());
            Assert.Equal(count == 6, output.TryGetProperty("archiveArguments", out _));
            if (count != 6)
                Assert.Contains(output.GetProperty("draftArguments").GetProperty("definition").GetProperty("nodes").EnumerateArray(),
                    node => node.GetProperty("kind").GetString() == "linear");
            var controller = output.GetProperty("controllerArguments");
            using var converted = JsonDocument.Parse(RobotControllerTools.MapRobotControllerCoordinates(
                output.GetProperty("draftArguments").GetProperty("definition"), controller.GetProperty("controller").GetString()!,
                controller.GetProperty("mapping").Deserialize<RobotControllerTools.AxisMapping[]>(JsonSerializerOptions.Web)!,
                JsonSerializer.SerializeToElement(new { J1 = 15 })));
            Assert.Equal(-15d, converted.RootElement.GetProperty("positions").GetProperty("A1").GetDouble());
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(Path.GetDirectoryName(path)!);
        }
    }

    [Fact]
    public void AppliesAThreePointRightHandedBaseEvenAtEulerGimbalLock()
    {
        using var setup = JsonDocument.Parse("""
            { "base": { "referencePoints": { "origin":[10,20,30], "xPoint":[10,20,35], "xyPoint":[10,25,32] } },
              "joints":[{"point":[3,4,0],"direction":[0,0,1],"min":-90,"max":90}],
              "flange":{"point":[3,4,2]} }
            """);
        var reference = setup.RootElement.GetProperty("base").GetProperty("referencePoints");
        using var calibration = JsonDocument.Parse(OsdTools.CalibrateRobotBase(reference));
        using var layout = JsonDocument.Parse(OsdTools.GenerateRobotLayout("Calibration fixture", setup.RootElement));
        var definition = layout.RootElement.GetProperty("draftArguments").GetProperty("definition");
        using var preview = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(definition));
        var nodes = preview.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var frame = nodes.Single(node => node.GetProperty("id").GetString() == "RobotBase").GetProperty("worldMatrix");
        var calculated = calibration.RootElement.GetProperty("worldMatrix");
        for (int i = 0; i < frame.GetArrayLength(); i++)
            Assert.Equal(calculated[i].GetDouble(), frame[i].GetDouble(), 9);
        var flange = nodes.Single(node => node.GetProperty("id").GetString() == "Flange").GetProperty("coordinatesMm");
        Assert.Equal(8d, flange[0].GetDouble(), 9);
        Assert.Equal(24d, flange[1].GetDouble(), 9);
        Assert.Equal(33d, flange[2].GetDouble(), 9);

        using var collinear = JsonDocument.Parse("""{"origin":[0,0,0],"xPoint":[1,2,3],"xyPoint":[2,4,6]}""");
        Assert.Contains("collinear", Assert.Throws<McpException>(() => OsdTools.CalibrateRobotBase(collinear.RootElement)).Message);
    }
}
