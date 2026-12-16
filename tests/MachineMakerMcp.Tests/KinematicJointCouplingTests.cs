using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicJointCouplingTests
{
    [Fact]
    public async Task ConvertsPanelCommandsBeforeComputingBothTreeAndXmlFrames()
    {
        var nodes = new List<object> { new { id = "Base", kind = "base" } };
        for (int i = 1; i <= 6; i++)
            nodes.Add(new
            {
                id = "Joint" + i, parent = i == 1 ? "Base" : "Joint" + (i - 1), kind = "rotary",
                address = "A" + i, direction = new[] { 0, 0, 1 },
                scale = i switch { 2 => 2, 3 or 6 => -1, _ => 1 }, min = -180, max = 180
            });
        var definition = JsonSerializer.SerializeToElement(new
        {
            name = "Coupled", group = "Robot", nodes,
            assembly = new { parallelJoints23 = true, connectedJoints34 = true, connectedJoints46 = true, connectedJoints56 = true }
        });
        var positions = JsonSerializer.SerializeToElement(new { A2 = 10, A3 = 2, A4 = 5, A5 = 8, A6 = 20 });
        JsonElement Model(string model) => JsonSerializer.SerializeToElement(new { model });
        JsonElement Solve(string model) => JsonSerializer.Deserialize<JsonElement>(
            OsdTools.PreviewMachineKinematics(definition, positions, Model(model)));
        var robot = Solve("Robot6Axes");
        var angles = robot.GetProperty("axisPositions");
        Assert.Equal(-8, angles.GetProperty("A3").GetDouble());
        Assert.Equal(7, angles.GetProperty("A6").GetDouble());
        Assert.Equal("connectedJoints34", robot.GetProperty("robotJointConversion").GetProperty("metadataOnly")[0].GetString());
        Assert.Equal(22, Solve("FanucCobot6").GetProperty("axisPositions").GetProperty("A3").GetDouble());
        Assert.Equal(20, Solve("Palletizing").GetProperty("axisPositions").GetProperty("A6").GetDouble());
        Assert.Equal(2, Solve("Internal").GetProperty("axisPositions").GetProperty("A3").GetDouble());
        Assert.Throws<McpException>(() => OsdTools.PreviewMachineKinematics(definition, positions,
            JsonSerializer.SerializeToElement(new { model = "Palletizing", addresses = new[] { "A1", "A3", "A2" } })));
        Assert.Throws<McpException>(() => OsdTools.PreviewMachineKinematics(definition,
            JsonSerializer.SerializeToElement(new { A2 = -180, A3 = 1 }), Model("Robot6Axes")));

        var folder = Directory.CreateTempSubdirectory("mm-robot-");
        try
        {
            KinematicTree.ForPreview(definition, out var xml);
            string path = Path.Combine(folder.FullName, "Robot.xml");
            xml.Save(path);
            var template = JsonSerializer.SerializeToElement(new { template = new { path, sha256 = OsdTools.Hash(File.ReadAllBytes(path)) } });
            using var preview = JsonDocument.Parse(await OsdTools.PreviewKinematicTemplate(template, positions, robotInput: Model("Robot6Axes")));
            Assert.True(JsonElement.DeepEquals(angles, preview.RootElement.GetProperty("axisPositions")));
        }
        finally { folder.Delete(true); }
    }
}
