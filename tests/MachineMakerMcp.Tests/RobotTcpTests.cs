using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class RobotTcpTests
{
    [Fact]
    public void ValidatesNativeRotationArityAndQuaternionMagnitude()
    {
        var job = new RobotTcpWorker.Job("AIMRobotTemplate", [10, 20, 30], [0, 0, 1], 12, null);

        RobotTcpWorker.Validate(job, "deg");
        Assert.Throws<InvalidDataException>(() => RobotTcpWorker.Validate(job, "quaternion"));
        Assert.Throws<InvalidDataException>(() => RobotTcpWorker.Validate(job with { Rotation = [0, 0, 0, 0] }, "quaternion"));
        RobotTcpWorker.Validate(job with { Rotation = [0, 0, 0, 1] }, "quaternion");
    }

    [Fact]
    public void ListsProfilesAndCalculatesEveryAvailableProfileWithoutEditorResources()
    {
        using var catalog = JsonDocument.Parse(RobotTcpTools.CalculateNativeRobotTcp(default));
        var metadata = catalog.RootElement;
        Assert.Equal("mm.native-robot-tcp/1", metadata.GetProperty("schema").GetString());
        Assert.Equal(JsonValueKind.Null, metadata.GetProperty("editorVersion").ValueKind);
        Assert.True(metadata.GetProperty("standalone").GetBoolean());
        var profiles = metadata.GetProperty("profiles").EnumerateArray().ToArray();
        Assert.Equal(82, profiles.Length);
        Assert.Equal(75, profiles.Count(p => p.GetProperty("available").GetBoolean()));
        Assert.Equal(profiles.Length, profiles.Select(p => p.GetProperty("template").GetString()).Distinct().Count());
        foreach (var profile in profiles)
        {
            string template = profile.GetProperty("template").GetString()!;
            double rootHalf = Math.Sqrt(0.5);
            double[] angles = profile.GetProperty("rotationUnits").GetString() switch
            {
                "quaternion" => [rootHalf, 0, 0, rootHalf],
                "rad" => [0.2, 0.3, 0.4],
                _ => [20, 30, 40]
            };
            if (!profile.GetProperty("available").GetBoolean())
            {
                var error = Assert.Throws<McpException>(() => Calculate(template, angles, 5));
                Assert.Equal("ROBOT_TCP_PROFILE_UNAVAILABLE", error.Message);
                continue;
            }
            var result = Calculate(template, angles, 5);
            Assert.True(AssemblyTools.IsRigid(Matrix(result, "tcpInToolOwner")));
            Assert.True(AssemblyTools.IsRigid(Matrix(result, "tcpVisualWithOwnerAtConnector")));
            Assert.Equal("Schema/Flange/Tcp", result.GetProperty("frameEdit").GetProperty("id").GetString());
        }
    }

    [Theory]
    [InlineData("AbbRobotTemplate")]
    [InlineData("FanucRobotTemplate")]
    [InlineData("KukaRobotTemplate")]
    [InlineData("UniversalRobotTemplate")]
    public void MatchesExistingTypedTcpProfiles(string template)
    {
        double half = Math.Sqrt(0.5);
        double[] rotation = template switch
        {
            "AbbRobotTemplate" => [0, half, 0, half],
            "UniversalRobotTemplate" => [0.2, -0.5, 0.8],
            _ => [30, -40, 85]
        };
        foreach (string orientation in new[] { "Default", "YNegative", "XPositive" })
        {
            var input = JsonSerializer.SerializeToElement(new
            {
                position = new[] { 10, 20, 30 }, rotation, toolLength = 12.5, toolOrientation = orientation
            });
            var existing = JsonSerializer.SerializeToElement(KinematicTcp.Calculate(template, input, null), JsonSerializerOptions.Web);
            var actual = Calculate(template, rotation, 12.5, orientation);
            Compare(Matrix(existing, "tcpInOwner"), Matrix(actual, "tcpInToolOwner"));
            Compare(Matrix(existing, "tcpVisualInConnector"), Matrix(actual, "tcpVisualWithOwnerAtConnector"));
        }
    }

    [Fact]
    public void AppliesTemplateRotationOrderAndToolLengthPlacement()
    {
        var aim = Calculate("AIMRobotTemplate", [90, 0, 90], 10);
        Compare([0, -1, 0, 10, 0, 0, -1, 30, 1, 0, 0, 30, 0, 0, 0, 1], Matrix(aim, "tcpInToolOwner"));

        var epson = Calculate("EpsonRobotTemplate", [90, 0, 0], 12);
        Compare([1, 0, 0, 20, 0, 0, -1, 10, 0, 1, 0, -18, 0, 0, 0, 1], Matrix(epson, "tcpInToolOwner"));
    }

    [Fact]
    public void UsesPanelUnitsAndSignForAxisAngleVectors()
    {
        var degrees = Calculate("uFactoryRobotTemplate", [0, 90, 0], 0);
        Compare([0, 0, 1, 10, 0, 1, 0, 20, -1, 0, 0, 30, 0, 0, 0, 1], Matrix(degrees, "tcpInToolOwner"));

        var inverse = Calculate("Elite_Cobot6Axes_Template", [0, Math.PI / 2, 0], 0);
        Compare([0, 0, -1, -10, 0, 1, 0, 20, 1, 0, 0, -30, 0, 0, 0, 1], Matrix(inverse, "tcpInToolOwner"));
    }

    private static JsonElement Calculate(string template, double[] angles, double length, string? orientation = null) =>
        JsonSerializer.Deserialize<JsonElement>(RobotTcpTools.CalculateNativeRobotTcp(default, template,
            [10, 20, 30], angles, length, orientation, "Schema/Flange/Tcp"));

    private static double[] Matrix(JsonElement result, string name) => result.GetProperty(name).Deserialize<double[]>()!;

    private static void Compare(double[] expected, double[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        foreach (var (a, b) in expected.Zip(actual)) Assert.Equal(a, b, 8);
    }
}
