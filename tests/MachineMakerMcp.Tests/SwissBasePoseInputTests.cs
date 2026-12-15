using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissBasePoseInputTests
{
    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    public void RejectsInvalidBasePoseShape(string pose)
    {
        using var input = JsonDocument.Parse(pose);
        AssertError("SWISS_BASE_FORMAT", input.RootElement);
    }

    [Theory]
    [InlineData("frame", "X1")]
    [InlineData("units", "in")]
    [InlineData("x1Mm", "1")]
    public void RejectsInvalidBasePoseFields(string field, string value)
    {
        var pose = CreatePose();
        pose[field] = value;
        AssertError("SWISS_BASE_FORMAT", pose);
    }

    [Theory]
    [InlineData("[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0]")]
    [InlineData("[2,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]")]
    [InlineData("[-1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]")]
    public void RejectsInvalidHomeMatrix(string matrix)
    {
        var pose = CreatePose();
        pose["x1ToBaseAtHome"] = JsonNode.Parse(matrix);
        AssertError("SWISS_BASE_MATRIX", pose);
    }

    [Fact]
    public void RejectsMissingSelectedAxis()
    {
        var pose = CreatePose();
        pose["expectedAxes"]!.AsArray().RemoveAt(1);
        AssertError("SWISS_BASE_AXES", pose);
    }

    [Theory]
    [InlineData(0, "parentRole", "\"X1\"")]
    [InlineData(1, "connection", "\"Rotary\"")]
    [InlineData(0, "units", "\"in\"")]
    [InlineData(1, "home", null)]
    [InlineData(0, "inverted", "true")]
    [InlineData(1, "scale", "2")]
    public void RejectsInvalidSelectedAxisProfile(int axisIndex, string field, string? json)
    {
        var pose = CreatePose();
        SetAxisField(pose, axisIndex, field, json);
        AssertError("SWISS_BASE_AXES", pose);
    }

    [Theory]
    [InlineData("x1Mm", 11d)]
    [InlineData("y1Mm", -11d)]
    public void RejectsAbsolutePositionOutsideAxisLimits(string axisPosition, double value)
    {
        var pose = CreatePose();
        pose[axisPosition] = value;
        AssertError("SWISS_BASE_RANGE", pose);
    }

    [Theory]
    [InlineData("x1Mm", "10.0000000000000001")]
    [InlineData("y1Mm", "-10.0000000000000001")]
    [InlineData("x1Mm", "1.0000000000000001")]
    [InlineData("y1Mm", "1e-500")]
    public void RejectsAbsolutePositionThatLosesPrecision(string axisPosition, string json)
    {
        var pose = CreatePose();
        pose[axisPosition] = JsonNode.Parse(json);
        AssertError("SWISS_BASE_PRECISION", pose);
    }

    [Theory]
    [InlineData("1e1", "-10.0000", 10d, -10d)]
    [InlineData("-10.00", "100e-1", -10d, 10d)]
    [InlineData("-0.0", "0.1", 0d, 0.1d)]
    public void AcceptsEquivalentAbsolutePositionLiterals(
        string xJson, string yJson, double expectedX, double expectedY)
    {
        var pose = CreatePose();
        pose["x1Mm"] = JsonNode.Parse(xJson);
        pose["y1Mm"] = JsonNode.Parse(yJson);

        using var preview = JsonDocument.Parse(
            SwissTools.PreviewSwissManualB(CreateSetup(), JsonSerializer.SerializeToElement(pose)));
        var matrix = preview.RootElement.GetProperty("basePose").GetProperty("x1ToBase");
        Assert.Equal(expectedX, matrix[3].GetDouble());
        Assert.Equal(expectedY, matrix[7].GetDouble());
    }

    [Fact]
    public void RejectsHomeOutsideAxisLimits()
    {
        var pose = CreatePose();
        SetAxisField(pose, 1, "home", "11");
        AssertError("SWISS_BASE_RANGE", pose);
    }

    [Fact]
    public void RejectsOverflowWhenSubtractingHomeFromAbsolutePosition()
    {
        var pose = CreatePose();
        SetAxisField(pose, 1, "min", "-1e308");
        SetAxisField(pose, 1, "max", "1e308");
        SetAxisField(pose, 1, "home", "-1e308");
        pose["x1Mm"] = 1e308;
        AssertError("SWISS_BASE_RANGE", pose);
    }

    [Theory]
    [InlineData("role", "\"Y1\"")]
    [InlineData("axis", "\"Y1\"")]
    [InlineData("directionInBaseAtHome", "[2,0,0]")]
    [InlineData("connection", null)]
    public void PreservesExpectedAxesParserErrors(string field, string? json)
    {
        var pose = CreatePose();
        SetAxisField(pose, 1, field, json);
        AssertError("SWISS_EXPECTED_AXES_INVALID", pose);
    }

    [Fact]
    public void XmlWarningsPreserveBothFramesAndDoNotMaskInvalidBasePose()
    {
        var setup = JsonSerializer.SerializeToElement(new
        {
            initialDeg = 0.1, designDeg = 0.1, centerInX1Mm = new[] { 0.0005, 0, 0 }, thicknessMm = 1,
            holderPositionsMm = new { lathe7 = new[] { 1, 2, -89.9990234375 }, axial11 = new[] { 1, 2, 3 } }
        });
        var pose = CreatePose();
        using var result = JsonDocument.Parse(SwissTools.PreviewSwissManualB(setup, JsonSerializer.SerializeToElement(pose)));
        var root = result.RootElement;
        Assert.Equal(new[] { "SWISS_ANGLE_PRECISION", "SWISS_DIMENSION_PRECISION", "SWISS_HOLDER_PRECISION" },
            root.GetProperty("xmlPrecisionErrors").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(0d, root.GetProperty("effectiveDeg").GetDouble());
        Assert.Equal(-89.9990234375, root.GetProperty("lathe7")[3].GetDouble());
        Assert.Equal(1.0005, root.GetProperty("basePose").GetProperty("axisBToBase")[3].GetDouble());

        pose["x1Mm"] = 11;
        var error = Assert.Throws<McpException>(() =>
            SwissTools.PreviewSwissManualB(setup, JsonSerializer.SerializeToElement(pose)));
        Assert.Equal("SWISS_BASE_RANGE", error.Message);
    }

    private static JsonObject CreatePose() => JsonNode.Parse("""
        {
            "frame": "Base",
            "units": "mm",
            "x1ToBaseAtHome": [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1],
            "x1Mm": 1,
            "y1Mm": -2,
            "expectedAxes": [
                {
                    "role": "Y1", "parentRole": "Base", "axis": "Y1", "connection": "Linear",
                    "directionInBaseAtHome": [0,1,0], "units": "mm", "min": -10, "max": 10,
                    "limitsEnabled": true, "control": "Continues", "home": 0, "design": 0,
                    "scale": 1, "inverted": false
                },
                {
                    "role": "X1", "parentRole": "Y1", "axis": "X1", "connection": "Linear",
                    "directionInBaseAtHome": [1,0,0], "units": "mm", "min": -10, "max": 10,
                    "limitsEnabled": true, "control": "Continues", "home": 0, "design": 0,
                    "scale": 1, "inverted": false
                }
            ]
        }
        """)!.AsObject();

    private static void SetAxisField(JsonObject pose, int axisIndex, string field, string? json)
    {
        var axis = pose["expectedAxes"]![axisIndex]!.AsObject();
        if (json is null)
            axis.Remove(field);
        else
            axis[field] = JsonNode.Parse(json);
    }

    private static void AssertError(string code, JsonObject pose) =>
        AssertError(code, JsonSerializer.SerializeToElement(pose));

    private static JsonElement CreateSetup() => JsonSerializer.SerializeToElement(new
    {
        initialDeg = 0,
        designDeg = 0,
        centerInX1Mm = new[] { 0, 0, 0 },
        thicknessMm = 1
    });

    private static void AssertError(string code, JsonElement pose)
    {
        var error = Assert.Throws<McpException>(() => SwissTools.PreviewSwissManualB(CreateSetup(), pose));
        Assert.Equal(code, error.Message);
    }
}
