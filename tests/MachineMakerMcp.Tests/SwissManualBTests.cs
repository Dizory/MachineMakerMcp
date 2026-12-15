using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class SwissManualBTests
{
    [Fact]
    public void EqualAnglesLeaveBothX1PointTransformsAtIdentity()
    {
        using var result = Preview(90, 90, [12.5, -25.25, 37.75], 23.75);
        var root = result.RootElement;
        Assert.Equal("mm.swiss-manual-b/1", root.GetProperty("schema").GetString());
        Assert.Equal("Type A (X2 - Y)", root.GetProperty("template").GetString());
        Assert.Equal("X1", root.GetProperty("frame").GetString());
        Assert.Equal("mm", root.GetProperty("units").GetString());
        Assert.Equal(0d, root.GetProperty("effectiveDeg").GetDouble());
        Assert.False(root.GetProperty("camVerified").GetBoolean());
        Assert.False(root.GetProperty("motionChecked").GetBoolean());
        Assert.False(root.GetProperty("chChecked").GetBoolean());
        Matrix(root, "axisB", [0,0,1,12.5, 0,1,0,-25.25, -1,0,0,37.75, 0,0,0,1]);
        Matrix(root, "lathe7", [0,0,1,3, -1,0,0,-1, 0,-1,0,-2, 0,0,0,1]);
        Matrix(root, "axial11", [0,-1,0,10.5, -1,0,0,-26.25, 0,0,-1,34.75, 0,0,0,1]);
        Matrix(root, "predictedCounter11", [-1,0,0,10.5, 0,-1,0,-26.25, 0,0,1,11, 0,0,0,1]);
        Matrix(root, "fixedTransform", [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1]);
        Matrix(root, "rotatingTransform", [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1]);
    }

    [Fact]
    public void PositiveQuarterTurnRotatesAroundShiftedCenterInX1()
    {
        using var result = Preview(90, 0, [8, -2, 5], 7);
        var root = result.RootElement;
        Assert.Equal(90d, root.GetProperty("effectiveDeg").GetDouble());
        Matrix(root, "axisB", [0,0,1,8, 1,0,0,-2, 0,1,0,5, 0,0,0,1]);
        Matrix(root, "lathe7", [0,0,1,3, -1,0,0,-1, 0,-1,0,-2, 0,0,0,1]);
        Matrix(root, "axial11", [0,-1,0,6, 0,0,1,1, -1,0,0,4, 0,0,0,1]);
        Matrix(root, "predictedCounter11", [-1,0,0,6, 0,0,-1,8, 0,-1,0,4, 0,0,0,1]);
        Matrix(root, "fixedTransform", [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1]);
        Matrix(root, "rotatingTransform", [1,0,0,0, 0,0,-1,3, 0,1,0,7, 0,0,0,1]);
    }

    [Fact]
    public void DesignAngleCanProduceNegativeQuarterTurn()
    {
        using var result = Preview(0, 90, [8, -2, 5], 7);
        var root = result.RootElement;
        Assert.Equal(-90d, root.GetProperty("effectiveDeg").GetDouble());
        Matrix(root, "axisB", [0,0,1,8, -1,0,0,-2, 0,-1,0,5, 0,0,0,1]);
        Matrix(root, "axial11", [0,-1,0,6, 0,0,-1,-5, 1,0,0,6, 0,0,0,1]);
        Matrix(root, "predictedCounter11", [-1,0,0,6, 0,0,1,-12, 0,1,0,6, 0,0,0,1]);
        Matrix(root, "rotatingTransform", [1,0,0,0, 0,0,1,-7, 0,-1,0,3, 0,0,0,1]);
    }

    [Fact]
    public void ObliqueRotationMatchesReferenceHolderTranslations()
    {
        using var result = Preview(65, 20, [12.5, -25.25, 37.75], 10);
        var root = result.RootElement;
        Assert.Equal(45d, root.GetProperty("effectiveDeg").GetDouble());
        const double diagonal = 0.7071067811865475;
        Matrix(root, "axial11", [
            0,-1,0,10.5, -diagonal,0,diagonal,-23.8357864376269,
            -diagonal,0,-diagonal,34.9215728752538, 0,0,0,1]);
        Matrix(root, "predictedCounter11", [
            -1,0,0,10.5, 0,-diagonal,-diagonal,-16.7647186257614,
            0,-diagonal,diagonal,27.8505050633883, 0,0,0,1]);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,0,0]}""")]
    [InlineData("""{"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,0,0],"thicknessMm":1,"extra":0}""")]
    [InlineData("""{"initialDeg":0,"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,0,0],"thicknessMm":1}""")]
    [InlineData("""{"initialDeg":"0","designDeg":0,"centerInX1Mm":[0,0,0],"thicknessMm":1}""")]
    [InlineData("""{"initialDeg":0,"designDeg":false,"centerInX1Mm":[0,0,0],"thicknessMm":1}""")]
    [InlineData("""{"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,0],"thicknessMm":1}""")]
    [InlineData("""{"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,null,0],"thicknessMm":1}""")]
    [InlineData("""{"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,0,0],"thicknessMm":"1"}""")]
    public void InvalidSetupShapeReturnsFormatError(string setup)
    {
        AssertSetupError("SWISS_B_FORMAT", setup);
    }

    [Theory]
    [InlineData("""{"initialDeg":-0.01,"designDeg":0,"centerInX1Mm":[0,0,0],"thicknessMm":1}""")]
    [InlineData("""{"initialDeg":0,"designDeg":90.01,"centerInX1Mm":[0,0,0],"thicknessMm":1}""")]
    [InlineData("""{"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,0,0],"thicknessMm":0}""")]
    [InlineData("""{"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,0,0],"thicknessMm":1e-500}""")]
    [InlineData("""{"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,0,0],"thicknessMm":-1}""")]
    [InlineData("""{"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,1e999,0],"thicknessMm":1}""")]
    [InlineData("""{"initialDeg":90,"designDeg":0,"centerInX1Mm":[0,1e308,0],"thicknessMm":1e308}""")]
    public void OutOfRangeInputOrCalculatedMatrixReturnsRangeError(string setup)
    {
        AssertSetupError("SWISS_B_RANGE", setup);
    }

    [Theory]
    [InlineData("90.000000000000001", "0")]
    [InlineData("0", "-1e-500")]
    [InlineData("45.250000000000001", "45.25")]
    [InlineData("45.25", "45.250000000000001")]
    public void RejectsRoundedAnglesBeforeTakingTheDifference(string initial, string design)
    {
        AssertSetupError("SWISS_ANGLE_PRECISION", $$"""
            {"initialDeg":{{initial}},"designDeg":{{design}},"centerInX1Mm":[0,0,0],"thicknessMm":1}
            """);
    }

    [Fact]
    public void EquivalentDecimalDimensionsAndHoldersMatchDefaults()
    {
        using var setup = JsonDocument.Parse("""
            {"initialDeg":0,"designDeg":0,"centerInX1Mm":[-0.00e-25,100e-3,3.00],"thicknessMm":10e-1,
             "holderPositionsMm":{"axial11":[1.00,2e0,30e-1],"lathe7":[100e-2,2,3.0]}}
            """);
        using var expected = Preview(0, 0, [0, 0.1, 3], 1);
        using var actual = JsonDocument.Parse(SwissTools.PreviewSwissManualB(setup.RootElement));
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement));
    }

    [Theory]
    [InlineData("[1.0000000000000001,0,0]", "1")]
    [InlineData("[0,-1e-500,0]", "1")]
    [InlineData("[0,0,1e-500]", "1")]
    [InlineData("[0,0,0]", "1.0000000000000001")]
    public void RejectsRoundedDimensionsBeforePlacement(string center, string thickness)
    {
        using var setup = JsonDocument.Parse($$"""
            {"initialDeg":0,"designDeg":0,"centerInX1Mm":{{center}},"thicknessMm":{{thickness}} }
            """);
        var error = Assert.Throws<McpException>(() => SwissTools.PreviewSwissManualB(setup.RootElement));
        Assert.Equal("SWISS_DIMENSION_PRECISION", error.Message);
        using var points = JsonDocument.Parse("""
            {"frame":"X1","units":"mm","lathe7":[3,-1,-2],"axial11":[-2,-1,-3]}
            """);
        var local = Assert.Throws<McpException>(() => SwissTools.LocalizeSwissHolders(setup.RootElement, points.RootElement));
        Assert.Equal("SWISS_DIMENSION_PRECISION", local.Message);
    }

    [Fact]
    public void PreviewAcceptsEquivalentSpellingsWithoutEnforcingXmlPrecision()
    {
        using var setup = JsonDocument.Parse("""
            {"initialDeg":-0.00e-25,"designDeg":100e-3,"centerInX1Mm":[0,0,0],"thicknessMm":1}
            """);
        using var preview = JsonDocument.Parse(SwissTools.PreviewSwissManualB(setup.RootElement));
        Assert.Equal(-0.1, preview.RootElement.GetProperty("effectiveDeg").GetDouble());
        Assert.Equal("SWISS_ANGLE_PRECISION", preview.RootElement.GetProperty("xmlPrecisionErrors")
            .EnumerateArray().Single().GetString());
    }

    [Theory]
    [InlineData(0.0005, 1)]
    [InlineData(1, 0.0005)]
    [InlineData(0.0005, 0.0005)]
    public void ReportsDimensionLossOnceWithoutRoundingThePose(double x, double thickness)
    {
        using var result = Preview(0, 0, [x, 0, 3], thickness);
        var root = result.RootElement;
        Assert.Equal("SWISS_DIMENSION_PRECISION", root.GetProperty("xmlPrecisionErrors")
            .EnumerateArray().Single().GetString());
        Assert.Equal(x, root.GetProperty("axisB")[3].GetDouble());
        Assert.Equal(-thickness, root.GetProperty("predictedCounter11")[11].GetDouble());
        Assert.False(root.TryGetProperty("basePose", out _));
    }

    [Fact]
    public void DecimalDimensionsCanSurviveXmlEvenWhenTheSameAngleCannot()
    {
        using var result = Preview(45.25, 12.5, [0.1, -0.1, 0], 0.1);
        Assert.False(result.RootElement.TryGetProperty("xmlPrecisionErrors", out _));
    }

    private static JsonDocument Preview(double initial, double design, double[] center, double thickness)
    {
        var setup = JsonSerializer.SerializeToElement(new
        {
            initialDeg = initial,
            designDeg = design,
            centerInX1Mm = center,
            thicknessMm = thickness
        });
        return JsonDocument.Parse(SwissTools.PreviewSwissManualB(setup));
    }

    private static void AssertSetupError(string code, string setup)
    {
        using var input = JsonDocument.Parse(setup);
        var error = Assert.Throws<McpException>(() => SwissTools.PreviewSwissManualB(input.RootElement));
        Assert.Equal(code, error.Message);
    }

    private static void Matrix(JsonElement result, string name, double[] expected)
    {
        var matrix = result.GetProperty(name);
        Assert.Equal(16, matrix.GetArrayLength());
        for (var index = 0; index < expected.Length; index++)
        {
            var actual = matrix[index].GetDouble();
            Assert.True(Math.Abs(actual - expected[index]) <= 1e-8,
                $"{name}[{index}] expected {expected[index]:R}, actual {actual:R}");
        }
    }
}
