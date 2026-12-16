using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class HeavyDutyPanelCommandTests
{
    [Fact]
    public void FollowJ2KeepsTheRequestedJ3WhileClampedAndResetsOnExplicitJ3()
    {
        var setup = JsonSerializer.SerializeToElement(new
        {
            joints = Enumerable.Range(0, 6).Select(i => new
            {
                point = new[] { i * 10, 0, 0 }, direction = new[] { 0, 0, 1 },
                min = -90, max = i == 2 ? 20 : 90
            }),
            flange = new { point = new[] { 60, 0, 0 } },
            links = new { joint21 = new { point = new[] { 10, 0, 0 } }, joint22 = new { point = new[] { 20, 0, 0 } } }
        });
        using var layout = JsonDocument.Parse(OsdTools.GenerateSpecializedRobotLayout("Heavy arm", "Robot6AxesHeavyDuty", setup));
        var definition = layout.RootElement.GetProperty("archiveArguments").GetProperty("definition");

        static double J3(JsonDocument command) => command.RootElement.GetProperty("positions").GetProperty("A3").GetDouble();
        static OsdTools.HeavyDutyFollowState State(JsonDocument command) =>
            command.RootElement.GetProperty("followState").Deserialize<OsdTools.HeavyDutyFollowState>(JsonSerializerOptions.Web)!;

        using var clamped = JsonDocument.Parse(OsdTools.ApplyHeavyDutyPanelCommand(definition, 0, 0, commandJ2: 60));
        Assert.Equal(20, J3(clamped));
        Assert.Equal(60, State(clamped).RequestedJ3);
        using var stillClamped = JsonDocument.Parse(OsdTools.ApplyHeavyDutyPanelCommand(definition, 60, 20, commandJ2: 45, followState: State(clamped)));
        Assert.Equal(20, J3(stillClamped));
        using var reset = JsonDocument.Parse(OsdTools.ApplyHeavyDutyPanelCommand(definition, 45, 20, commandJ3: -5, followState: State(stillClamped)));
        using var resumed = JsonDocument.Parse(OsdTools.ApplyHeavyDutyPanelCommand(definition, 45, -5, commandJ2: 50, followState: State(reset)));
        Assert.Equal(0, J3(resumed));
    }
}
