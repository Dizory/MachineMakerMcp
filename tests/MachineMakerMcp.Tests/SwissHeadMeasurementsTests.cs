using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp.Tests;

public sealed class SwissHeadMeasurementsTests
{
    [Fact]
    public void MeasurementInputIsOptionalInThePublishedToolSchema()
    {
        var tool = McpServerTool.Create(typeof(OsdTools).GetMethod(nameof(OsdTools.PrepareSwissControlExample))!);
        var schema = tool.ProtocolTool.InputSchema;
        Assert.True(schema.GetProperty("properties").TryGetProperty("measurements", out _));
        if (schema.TryGetProperty("required", out var required))
            Assert.Empty(required.EnumerateArray());
    }

    [Fact]
    public async Task RejectsDuplicatePointNames()
    {
        string json = Measurements().ToJsonString().Replace("\"F1\":", "\"F0\":");
        var input = JsonSerializer.Deserialize<JsonElement>(json);
        var error = await Assert.ThrowsAsync<McpException>(() =>
            OsdTools.PrepareSwissControlExample(measurements: input));
        Assert.Equal("SWISS_MEASUREMENTS_INVALID", error.Message);
    }

    [Theory]
    [InlineData(27)]
    [InlineData(-90)]
    [InlineData(163.25)]
    public async Task AcceptsTranslatedHeadWithRollAboutPositiveX(double roll)
    {
        JsonElement result = await Verify(Measurements(roll: roll));

        Assert.True(result.GetProperty("matches").GetBoolean());
        Assert.Empty(result.GetProperty("differences").EnumerateArray());
        Assert.Equal(0.001, result.GetProperty("toleranceMm").GetDouble());
        Assert.Equal(1.750354828577, result.GetProperty("r5ChordMm").GetDouble(), 9);
        foreach (string flag in new[] { "absoluteHomeChecked", "camVerified", "motionChecked", "chChecked" })
            Assert.False(result.GetProperty(flag).GetBoolean(), flag);
        Assert.False(result.TryGetProperty("directory", out _));
    }

    [Fact]
    public async Task ReportsReverseRotationEvenWithMatchingChord()
    {
        JsonElement result = await Verify(Measurements(lastB: 38.5));

        JsonElement difference = AssertDifference(result, 3, "r5DeltaInX1Mm");
        Assert.Equal(1.750354828577, result.GetProperty("r5ChordMm").GetDouble(), 9);
        Assert.Equal(3, difference.GetProperty("expected").GetArrayLength());
        Assert.Equal(3, difference.GetProperty("actual").GetArrayLength());
        Assert.True(difference.GetProperty("errorMm").GetDouble() > 0.001);
    }

    [Theory]
    [InlineData(0, "F1", -20, "F1FromF0InBaseMm")]
    [InlineData(3, "F0", 1, "F0DeltaInBaseMm")]
    [InlineData(2, "R5", -2, "r5DeltaInBaseMm")]
    public async Task ReportsWrongGeometry(int step, string anchor, double offset, string field)
    {
        JsonObject data = Measurements();
        var point = data["steps"]![step]!["points"]![anchor]!.AsArray();
        point[0] = point[0]!.GetValue<double>() + offset;

        AssertDifference(await Verify(data), step, field);
    }

    [Fact]
    public async Task ReportsCollapsedEdgeWithoutCalculatingChord()
    {
        JsonObject data = Measurements();
        JsonNode points = data["steps"]![0]!["points"]!;
        points["F3"] = points["F0"]!.DeepClone();

        JsonElement result = await Verify(data);
        AssertDifference(result, 0, "F3FromF0InX1Mm");
        Assert.False(result.TryGetProperty("r5ChordMm", out _));
    }

    [Theory]
    [InlineData(0.0009, true)]
    [InlineData(0.0011, false)]
    public async Task AppliesLengthToleranceToEuclideanError(double offset, bool matches)
    {
        JsonObject data = Measurements();
        var point = data["steps"]![3]!["points"]!["R5"]!.AsArray();
        for (int axis = 0; axis < 2; axis++)
            point[axis] = point[axis]!.GetValue<double>() + offset / Math.Sqrt(2);

        Assert.Equal(matches, (await Verify(data)).GetProperty("matches").GetBoolean());
    }

    [Fact]
    public async Task AppliesAxisLabelToleranceSeparatelyFromGeometry()
    {
        JsonObject data = Measurements();
        JsonNode firstStep = data["steps"]![0]!;
        firstStep["x1Mm"] = 0.9e-8;
        Assert.True((await Verify(data)).GetProperty("matches").GetBoolean());

        firstStep["x1Mm"] = 1.1e-8;
        await AssertInvalid(data);
    }

    [Theory]
    [InlineData("frame", "\"X1\"")]
    [InlineData("units", "\"in\"")]
    [InlineData("manifestSha256", "\"wrong\"")]
    [InlineData("steps", "[]")]
    public async Task RejectsInvalidCheckpointHeader(string property, string json)
    {
        JsonObject data = Measurements();
        data[property] = JsonNode.Parse(json);

        await AssertInvalid(data);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("\"0\"")]
    [InlineData("1e400")]
    public async Task RejectsInvalidCoordinate(string json)
    {
        JsonObject data = Measurements();
        data["steps"]![0]!["points"]!["F0"]![1] = JsonNode.Parse(json);

        await AssertInvalid(data);
    }

    private static JsonElement AssertDifference(JsonElement result, int step, string field)
    {
        Assert.False(result.GetProperty("matches").GetBoolean());
        return Assert.Single(result.GetProperty("differences").EnumerateArray(),
            item => item.GetProperty("step").GetInt32() == step && item.GetProperty("field").GetString() == field);
    }

    private static async Task AssertInvalid(JsonObject data)
    {
        var exception = await Assert.ThrowsAsync<McpException>(() => Verify(data));
        Assert.Equal("SWISS_MEASUREMENTS_INVALID", exception.Message);
    }

    private static async Task<JsonElement> Verify(JsonObject data) =>
        JsonSerializer.Deserialize<JsonElement>(
            await OsdTools.PrepareSwissControlExample(measurements: JsonSerializer.SerializeToElement(data)));

    private static JsonObject Measurements(double roll = 27, double lastB = 52)
    {
        (double X, double Y, double B)[] labels = [(0, 0, 45.25), (25.5, 0, 45.25), (25.5, 32, 45.25), (25.5, 32, 52)];
        var steps = labels.Select(label =>
        {
            double[] radius = RotateX(50, 14, 5, label.B == 52 ? lastB : label.B);
            return new
            {
                x1Mm = label.X,
                y1Mm = label.Y,
                bDeg = label.B,
                points = new
                {
                    F0 = InBase(-17.5, -30.25, 52.75),
                    F1 = InBase(-7.5, -30.25, 52.75),
                    F3 = InBase(-17.5, -20.25, 52.75),
                    R5 = InBase(12.5 + radius[0], -25.25 + radius[1], 37.75 + radius[2])
                }
            };

            double[] InBase(double x, double y, double z)
            {
                double[] point = RotateX(x, y, z, roll);
                return [point[0] + 103 + label.X, point[1] - 41 + label.Y, point[2] + 18];
            }
        });

        return JsonSerializer.SerializeToNode(new
        {
            frame = "Base",
            units = "mm",
            manifestSha256 = "216f5b201474d4660f3b2452bf9c72493904994241c062a8a0ca1cb3bac228d5",
            steps
        })!.AsObject();
    }

    private static double[] RotateX(double x, double y, double z, double degrees)
    {
        var (sine, cosine) = Math.SinCos(degrees * Math.PI / 180);
        return [x, y * cosine - z * sine, y * sine + z * cosine];
    }
}
