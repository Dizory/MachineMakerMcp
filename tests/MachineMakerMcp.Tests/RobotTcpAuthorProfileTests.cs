using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class RobotTcpAuthorProfileTests
{
    [Fact]
    public void ReusesAuthoredRotationAtThePalletizingFlange()
    {
        const string template = "ShopPallet";
        var profile = JsonSerializer.SerializeToElement(new
        {
            schema = "mm.robot-tcp-profile/1", template,
            rotationFields = new[] { "Yaw", "Pitch", "Roll" },
            turns = new[] { new { axis = 3, field = 1 }, new { axis = 2, field = -2 }, new { axis = 1, field = 3 } }
        });
        using var computed = JsonDocument.Parse(RobotTcpTools.CalculateNativeRobotTcp(default, template,
            [0, 0, 0], [90, 0, 0], 0, tcpProfile: profile));
        var tcp = computed.RootElement;
        Assert.Equal("authorProfile", tcp.GetProperty("mappingChoice").GetString());
        var setup = JsonSerializer.SerializeToElement(new
        {
            joints = Enumerable.Range(0, 4).Select(i => new
            {
                point = new[] { i * 10, 0, 0 }, direction = new[] { 0, 0, 1 }, min = -90, max = 90
            }),
            flange = new { point = new[] { 40, 0, 0 } },
            links = new { horizontalYoke = new { point = new[] { 0, 0, 0 } },
                horizontalLock = new { point = new[] { 20, 0, 0 } } },
            nativeTcp = new { position = new[] { 0, 0, 0 }, rotation = new[] { 90, 0, 0 },
                toolLength = 0, tcpProfile = tcp.GetProperty("tcpProfile") }
        });
        using var layout = JsonDocument.Parse(OsdTools.GenerateSpecializedRobotLayout("Shop pallet", "Palletizing", setup, template));
        var definition = layout.RootElement.GetProperty("draftArguments").GetProperty("definition");
        var node = KinematicTree.ForPreview(definition).Nodes.Single(node => node.Kind == "tool");
        var matrix = tcp.GetProperty("tcpInToolOwner");
        Assert.Equal(1d, matrix[4].GetDouble(), 9);
        Assert.Equal(90d, node.Rotation[2], 9);
    }
}
