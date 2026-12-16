using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class KinematicRobotLayoutTests
{
    [Fact]
    public void RobotSpecCarriesDownstreamJointsThroughAlignment()
    {
        static object Joint(int x, int z, int[] direction) => new
        {
            axis = new { point = new[] { x, 0, z }, direction }, min = -180, max = 180
        };
        var input = RobotSpecification.Validate(JsonSerializer.SerializeToElement(new
        {
            name = "Arm", @class = "Robot6Axes", joints = new[]
            {
                Joint(0,0,[0,0,1]), Joint(0,10,[0,1,0]), Joint(20,10,[0,1,0]),
                Joint(30,10,[0,0,-1]), Joint(30,20,[0,1,0]), Joint(30,30,[0,0,-1])
            }
        }));
        var saved = RobotSpecification.Canonical(input);
        RobotSpecification.Compare(input, saved, out var changed);
        Assert.Contains(2, changed);
        var joints = saved.GetProperty("joints");
        Assert.Equal(-90d, joints[1].GetProperty("designTime").GetDouble(), 8);
        var elbow = joints[2].GetProperty("axis").GetProperty("point");
        Assert.Equal(0d, elbow[0].GetDouble(), 8);
        Assert.Equal(30d, elbow[2].GetDouble(), 8);
    }

    [Fact]
    public void AbsoluteDesignJointsCarryTheFlangeAndToolFrameThroughMotion()
    {
        using var setup = JsonDocument.Parse("""
            {
              "base":{"origin":[100,200,300],"rotation":[0,0,90]},
              "joints":[
                {"address":"B1","point":[10,0,20],"direction":[0,0,1],"min":-180,"max":180,"home":15,"design":15},
                {"address":"B2","point":[10,0,40],"direction":[0,2,0],"min":-180,"max":180,"home":35,"design":35},
                {"point":[20,0,40],"direction":[0,1,0],"min":-180,"max":180},
                {"point":[25,0,40],"direction":[1,0,0],"min":-180,"max":180},
                {"point":[30,0,40],"direction":[0,1,0],"min":-180,"max":180},
                {"point":[35,0,40],"direction":[1,0,0],"min":-180,"max":180}
              ],
              "flange":{"point":[40,0,40],"rotation":[0,0,90]},
              "tcp":{"origin":[5,0,12],"applications":["Gripper"]},
              "assembly":{"connectedJoints34":true}
            }
            """);
        using var layout = JsonDocument.Parse(OsdTools.GenerateRobotLayout("Synthetic robot", setup.RootElement, "Robot6Axes"));
        var result = layout.RootElement;
        var definition = result.GetProperty("draftArguments").GetProperty("definition");
        var colored = System.Text.Json.Nodes.JsonNode.Parse(definition.GetRawText())!;
        colored["visual"] = JsonSerializer.SerializeToNode(new { palette = "Marine" });
        KinematicTree.ForPreview(JsonSerializer.SerializeToElement(colored), out var xml);
        Assert.Equal(8, xml.Descendants("VisualProperties").Count(e => e.Element("Color") != null));
        var robotInput = result.GetProperty("robotInput");
        Assert.Equal("Robot", definition.GetProperty("group").GetString());
        Assert.Equal(new[] { "B1", "B2", "A3", "A4", "A5", "A6" },
            robotInput.GetProperty("addresses").EnumerateArray().Select(value => value.GetString()));

        using var design = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(definition,
            JsonSerializer.SerializeToElement(new { B1 = 15, B2 = 35 }), robotInput));
        AssertPoint(Node(design, "Flange"), 100, 240, 340);
        AssertPoint(Node(design, "TCP"), 95, 240, 352);

        using var moved = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(definition,
            JsonSerializer.SerializeToElement(new { B1 = 105, B2 = 125 }), robotInput));
        AssertPoint(Node(moved, "Flange"), 100, 210, 310);
        var tcp = Node(moved, "TCP");
        AssertPoint(tcp, 88, 205, 310);
        Assert.Equal("tool", tcp.GetProperty("kind").GetString());
        var matrix = tcp.GetProperty("worldMatrix");
        Assert.Equal(-1, matrix[2].GetDouble(), 9);
        Assert.Equal(0, matrix[6].GetDouble(), 9);
        Assert.Equal(0, matrix[10].GetDouble(), 9);
    }

    private static JsonElement Node(JsonDocument preview, string id) =>
        preview.RootElement.GetProperty("nodes").EnumerateArray().Single(node => node.GetProperty("id").GetString() == id);

    private static void AssertPoint(JsonElement node, double x, double y, double z)
    {
        var point = node.GetProperty("coordinatesMm");
        Assert.Equal(x, point[0].GetDouble(), 9);
        Assert.Equal(y, point[1].GetDouble(), 9);
        Assert.Equal(z, point[2].GetDouble(), 9);
    }
}
