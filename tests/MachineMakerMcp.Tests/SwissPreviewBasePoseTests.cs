using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp.Tests;

public sealed class SwissPreviewBasePoseTests
{
    [Fact]
    public void ConfirmedReadbackFeedsManualBAndAppliesTravelFromHomeOnce()
    {
        var (data, rows) = Fixture();
        var pose = Assert.IsType<JsonObject>(MakePose(data, rows));
        Assert.Equal("Base", pose["frame"]!.GetValue<string>());
        Assert.Equal("mm", pose["units"]!.GetValue<string>());
        Assert.Equal(-2d, pose["x1Mm"]!.GetValue<double>());
        Assert.Equal(10d, pose["y1Mm"]!.GetValue<double>());
        Assert.Equal(data.X1ToBaseAtReadback, pose["x1ToBaseAtHome"]!.Deserialize<double[]>());
        var expectedAxes = pose["expectedAxes"]!.AsArray();
        Assert.Equal(2, expectedAxes.Count);
        foreach (var axis in expectedAxes)
        {
            string role = axis!["role"]!.GetValue<string>();
            Assert.True(JsonNode.DeepEquals(rows.Single(row => row!["role"]!.GetValue<string>() == role), axis));
        }
        Assert.Equal(new[] { "Y1", "X1" }, expectedAxes.Select(axis => axis!["role"]!.GetValue<string>()));

        var setup = JsonSerializer.SerializeToElement(new
        {
            initialDeg = 0, designDeg = 0, centerInX1Mm = new[] { 0, 0, 0 }, thicknessMm = 1
        });
        Assert.Equal(data.X1ToBaseAtReadback, PreviewAtPose());

        pose["x1Mm"] = 3d;
        pose["y1Mm"] = 7d;
        Assert.Equal(new double[] { 1, 0, 0, 2, 0, 1, 0, 3, 0, 0, 1, 4, 0, 0, 0, 1 }, PreviewAtPose());

        double[] PreviewAtPose()
        {
            using var preview = JsonDocument.Parse(
                SwissTools.PreviewSwissManualB(setup, JsonSerializer.SerializeToElement(pose)));
            return preview.RootElement.GetProperty("basePose").GetProperty("x1ToBase").Deserialize<double[]>()!;
        }
    }

    [Fact]
    public void UsesSpecifiedDirectionWithinToleranceAndOmitsAmbiguousAddresses()
    {
        var (data, rows) = Fixture();
        rows[0]!["directionInBaseAtHome"]![0] = 1e-10;
        var pose = MakePose(data, rows);
        Assert.Equal(1e-10, pose!["expectedAxes"]![0]!["directionInBaseAtHome"]![0]!.GetValue<double>());
        rows[2]!["axis"] = "Y1";
        Assert.Null(MakePose(data, rows));
    }

    [Fact]
    public void UnconfirmedHomeOmitsPreviewPose()
    {
        var (data, rows) = Fixture();
        Assert.Null(MakePose(data with { HomeCoreSha256 = null }, rows));
    }

    [Theory]
    [InlineData("home")]
    [InlineData("design")]
    [InlineData("scale")]
    [InlineData("inverted")]
    public void IncompleteAxisRowOmitsPreviewPose(string property)
    {
        var (data, rows) = Fixture();
        rows[1]!.AsObject().Remove(property);
        Assert.Null(MakePose(data, rows));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MismatchInEitherToolPathOmitsPreviewPose(bool lathe)
    {
        var (data, rows) = Fixture();
        var chains = data.KinematicChains!;
        var path = lathe ? chains.Lathe7 : chains.Axial11;
        path[2] = path[2] with { Joint = path[2].Joint! with { Max = 49 } };
        Assert.Null(MakePose(data, rows));
    }

    [Theory]
    [InlineData("max", "9")]
    [InlineData("scale", "2")]
    [InlineData("inverted", "true")]
    public void MatchingButUnsupportedAxisOmitsPreviewPose(string property, string json)
    {
        var (data, rows) = Fixture();
        rows[0]![property] = JsonNode.Parse(json);
        var chains = data.KinematicChains!;
        var node = chains.Lathe7[1];
        var joint = node.Joint!;
        var unsupported = property switch
        {
            "max" => joint with { Max = 9 },
            "scale" => joint with { Scale = 2 },
            _ => joint with { Inverted = true }
        };
        chains.Lathe7[1] = chains.Axial11[1] = node with { Joint = unsupported };
        Assert.Null(MakePose(data, rows));
    }

    private static JsonObject? MakePose(SwissNative.ReadBack data, JsonArray rows) =>
        SwissAxisComparison.Parse(JsonSerializer.SerializeToElement(rows)).PreviewBasePose(data);

    private static (SwissNative.ReadBack Data, JsonArray Rows) Fixture()
    {
        var holders = new SwissNative.HolderReadback(0, 6,
            new(7, "X1", "X1TurnBlockNode", "ToolHolderNode", "Fixed", true),
            new(11, "B", "BTools1BlockNode", "ToolHolderNode", "Fixed", true));
        static SwissChainNode Linear(string name, double home, double design, double[] direction) =>
            new(Guid.NewGuid().ToString(), name, name, "Linear", null,
                new("mm", -50, 50, true, home, design, 1, false, "Continues", direction));
        SwissChainNode[] path = [
            new(Guid.NewGuid().ToString(), "Base", null, "Unset", null, null),
            Linear("Y1", 10, 4, [0, 1, 0]), Linear("X1", -2, 1, [1, 0, 0])];
        var b = new SwissChainNode(Guid.NewGuid().ToString(), "B", "B", "Rotary", null,
            new("deg", 0, 90, true, 0, 0, 1, false, "Manual", [0, 0, 1]));
        var chains = new SwissChains(path, [.. path, b], [], []);
        double[] homePose = [1, 0, 0, -3, 0, 1, 0, 6, 0, 0, 1, 4, 0, 0, 0, 1];
        var data = new SwissNative.ReadBack("19.0.0.5", true, true, holders, chains, homePose)
        {
            HomeCoreSha256 = EditorBuild.CoreEe2cac
        };
        var rows = JsonNode.Parse("""
            [
                {"role":"Y1","parentRole":"Base","axis":"Y1","connection":"Linear","directionInBaseAtHome":[0,1,0],
                 "units":"mm","min":-50,"max":50,"limitsEnabled":true,"control":"Continues","home":10,"design":4,"scale":1,"inverted":false},
                {"role":"X1","parentRole":"Y1","axis":"X1","connection":"Linear","directionInBaseAtHome":[1,0,0],
                 "units":"mm","min":-50,"max":50,"limitsEnabled":true,"control":"Continues","home":-2,"design":1,"scale":1,"inverted":false},
                {"role":"B","parentRole":"X1","axis":"B","connection":"Rotary","directionInBaseAtHome":[0,0,1],
                 "units":"deg","min":0,"max":90,"limitsEnabled":true,"control":"Manual"}
            ]
            """)!.AsArray();
        return (data, rows);
    }
}
