using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class KinematicRobotLayoutTests
{
    [Fact]
    public void PanelRoundTripUsesOriginalSourcesAcrossCoupledJoints()
    {
        var setup = JsonSerializer.SerializeToElement(new
        {
            joints = Enumerable.Range(0, 6).Select(i => new
            {
                point = new[] { 10 * i, 0, 0 }, direction = new[] { 0, 0, 1 }, min = -180, max = 180
            }),
            flange = new { point = new[] { 60, 0, 0 } }
        });
        using var layout = JsonDocument.Parse(OsdTools.GenerateRobotLayout("Coupled", setup, "Robot6Axes"));
        var definition = layout.RootElement.GetProperty("draftArguments").GetProperty("definition");
        var robotInput = JsonSerializer.SerializeToElement(new
        {
            model = "Robot6Axes", couplings = new { j23 = -0.5, j34 = 2, j46 = -1, j56 = 0.25 }
        });
        var panel = JsonSerializer.SerializeToElement(new { A1 = 1, A2 = 20, A3 = 30, A4 = 40, A5 = 50, A6 = 60 });
        using var forward = JsonDocument.Parse(OsdTools.ConvertRobotJointCoordinates(definition, robotInput, panel));
        var internalPositions = forward.RootElement.GetProperty("positions");
        Assert.Equal(20, internalPositions.GetProperty("A3").GetDouble());
        Assert.Equal(100, internalPositions.GetProperty("A4").GetDouble());
        Assert.Equal(32.5, internalPositions.GetProperty("A6").GetDouble());
        using var inverse = JsonDocument.Parse(OsdTools.ConvertRobotJointCoordinates(
            definition, robotInput, internalPositions, "internalToPanel"));
        foreach (var position in panel.EnumerateObject())
            Assert.Equal(position.Value.GetDouble(), inverse.RootElement.GetProperty("positions").GetProperty(position.Name).GetDouble());
    }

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

    [Fact]
    public void StandaloneHeavyRobotUsesMeasuredTcpAndExplicitPanelCouplings()
    {
        var setup = JsonSerializer.SerializeToElement(new
        {
            joints = Enumerable.Range(0, 6).Select(i => new
            {
                point = new[] { 10 * i, 0, 0 }, direction = new[] { 0, 0, 1 }, min = -180, max = 180
            }),
            flange = new { point = new[] { 60, 0, 0 } },
            nativeTcp = new { measuredFrame = new[] { 0, 0, 1, 5, 0, 1, 0, 0, -1, 0, 0, 12, 0, 0, 0, 1 } },
            jointCouplings = new { j23 = -0.5, j34 = 2 }
        });
        using var layout = JsonDocument.Parse(OsdTools.GenerateRobotLayout("Heavy arm", setup, "Robot6Axes",
            "Estun_Robot6AxesHeavyDuty_Template"));
        var result = layout.RootElement;
        var definition = result.GetProperty("draftArguments").GetProperty("definition");
        var robotInput = result.GetProperty("robotInput");
        using var home = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(definition,
            JsonSerializer.SerializeToElement(new { }), robotInput));
        AssertPoint(Node(home, "TCP"), 65, 0, 12);
        Assert.Equal(1, Node(home, "TCP").GetProperty("worldMatrix")[2].GetDouble(), 9);

        using var panel = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(definition,
            JsonSerializer.SerializeToElement(new { A2 = 20, A3 = 15 }), robotInput));
        using var internalPose = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(definition,
            JsonSerializer.SerializeToElement(new { A2 = 20, A3 = 5, A4 = 30 })));
        Assert.Equal(Node(internalPose, "TCP").GetProperty("worldMatrix").GetRawText(),
            Node(panel, "TCP").GetProperty("worldMatrix").GetRawText());
    }

    [Fact]
    public void StandaloneWorkpieceRobotExportsMovingWorkpieceAndFixedTool()
    {
        using var setup = JsonDocument.Parse("""
            {
              "joints":[{"point":[0,0,0],"direction":[0,0,1],"min":-180,"max":180}],
              "flange":{"point":[20,0,0]},
              "workpieceOnFlange":{"measuredFrame":[1,0,0,5,0,1,0,0,0,0,1,4,0,0,0,1]},
              "fixedTool":{"measuredFrame":[1,0,0,50,0,1,0,0,0,0,1,4,0,0,0,1]}
            }
            """);
        using var catalog = JsonDocument.Parse(OsdTools.InspectStandardTemplate());
        var standalone = catalog.RootElement.GetProperty("standaloneRobotProfiles").EnumerateArray()
            .ToDictionary(item => item.GetProperty("id").GetString()!);
        Assert.All(catalog.RootElement.GetProperty("robotLayouts").EnumerateArray(),
            item => Assert.Contains(item.GetProperty("id").GetString()!, standalone.Keys));
        Assert.Equal("workpieceOnFlange", standalone["AbbRobotTemplateWH"].GetProperty("mode").GetString());
        Assert.Equal("measuredTcp", standalone["AbbRobotTemplateToolX"].GetProperty("mode").GetString());

        using var layout = JsonDocument.Parse(OsdTools.GenerateRobotLayout("Fixture arm", setup.RootElement,
            robotProfile: "AbbRobotTemplateWH"));
        var result = layout.RootElement;
        Assert.Equal(JsonValueKind.Null, result.GetProperty("tcpNode").ValueKind);
        var definition = result.GetProperty("draftArguments").GetProperty("definition");
        KinematicTree.ForPreview(definition, out var xml);
        var workpiece = xml.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == "FlangeWorkpiece");
        Assert.Equal("TWorkpieceHolderNode", (string?)workpiece.Attribute("Type"));
        Assert.Equal("Flange", (string?)workpiece.Parent!.Parent!.Attribute("ID"));
        var tool = xml.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == "FixedTool");
        Assert.Equal("TToolHolderNode", (string?)tool.Attribute("Type"));
        Assert.Equal("Schema", tool.Parent!.Name.LocalName);

        using var pose = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(definition,
            JsonSerializer.SerializeToElement(new { A1 = 90 })));
        AssertPoint(Node(pose, "FlangeWorkpiece"), 0, 25, 4);
        AssertPoint(Node(pose, "FixedTool"), 50, 0, 4);

        var toolX = JsonSerializer.SerializeToElement(new
        {
            joints = setup.RootElement.GetProperty("joints"),
            flange = setup.RootElement.GetProperty("flange"),
            nativeTcp = setup.RootElement.GetProperty("fixedTool")
        });
        using var measured = JsonDocument.Parse(OsdTools.GenerateRobotLayout("Measured arm", toolX,
            robotProfile: "AbbRobotTemplateToolX"));
        using var measuredPose = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(
            measured.RootElement.GetProperty("draftArguments").GetProperty("definition")));
        AssertPoint(Node(measuredPose, "TCP"), 70, 0, 4);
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
