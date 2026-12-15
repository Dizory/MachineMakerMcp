using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class SwissHolderLocalizationTests
{
    private const string ZeroAngleSetup =
        """{"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,0,0],"thicknessMm":1}""";
    private const string ValidPoints =
        """{"frame":"X1","units":"mm","lathe7":[3,-1,-2],"axial11":[-2,-1,-3]}""";

    [Theory]
    [InlineData(45.25, 12.5, 7.103145489375351, 3.0943137316586924)]
    [InlineData(0, 90, 15.75, -15.875)]
    public void RecoversLocalPositionsFromReferencePoints(double initial, double design, double y, double z)
    {
        double[] latheInX1 = [6.75, -4.25, 5.5];
        double[] axialInX1 = [-12.75, y, z];
        var setup = JsonSerializer.SerializeToElement(new
        {
            initialDeg = initial,
            designDeg = design,
            centerInX1Mm = new[] { -4.5, 6.25, -8.75 },
            thicknessMm = 23.75
        });
        var points = JsonSerializer.SerializeToElement(new
        {
            frame = "X1",
            units = "mm",
            lathe7 = latheInX1,
            axial11 = axialInX1
        });

        using var result = JsonDocument.Parse(SwissTools.LocalizeSwissHolders(setup, points));
        var root = result.RootElement;
        var locals = root.GetProperty("holderPositionsMm");
        var reconstructed = root.GetProperty("reconstructedInX1Mm");
        CheckPair(locals, [4.25, -5.5, 6.75], [-7.125, 8.25, -9.5]);
        CheckPair(reconstructed, latheInX1, axialInX1);
        CheckPair(root.GetProperty("deltaInX1Mm"), [0, 0, 0], [0, 0, 0]);
        Assert.False(root.GetProperty("camVerified").GetBoolean());
        Assert.False(root.GetProperty("motionChecked").GetBoolean());
        Assert.False(root.GetProperty("chChecked").GetBoolean());

        var previewSetup = JsonSerializer.SerializeToElement(new
        {
            initialDeg = initial,
            designDeg = design,
            centerInX1Mm = new[] { -4.5, 6.25, -8.75 },
            thicknessMm = 23.75,
            holderPositionsMm = locals
        });
        using var preview = JsonDocument.Parse(SwissTools.PreviewSwissManualB(previewSetup));
        CheckPair(reconstructed, Translation(preview.RootElement.GetProperty("lathe7")),
            Translation(preview.RootElement.GetProperty("axial11")));
    }

    [Fact]
    public void XmlCandidateReportsRoundedPositionsAndSignedDeltas()
    {
        const double original = 89.9990234375;
        const double rounded = 89.99902;
        const double small = 0.0009765625;
        using var result = Localize(ZeroAngleSetup,
            """
            {"frame":"X1","units":"mm","lathe7":[0,-89.9990234375,-0.0009765625],
            "axial11":[-0.0009765625,89.9990234375,0.0009765625]}
            """);

        var root = result.RootElement;
        CheckPair(root.GetProperty("holderPositionsMm"), [original, small, 0], [-original, small, -small]);
        CheckPair(root.GetProperty("deltaInX1Mm"), [0, 0, 0], [0, 0, 0]);
        var candidate = root.GetProperty("xmlCandidate");
        Assert.True(candidate.GetProperty("changed").GetBoolean());
        CheckPair(candidate.GetProperty("holderPositionsMm"), [rounded, small, 0], [-rounded, small, -small]);
        CheckPair(candidate.GetProperty("reconstructedInX1Mm"), [0, -rounded, -small], [-small, rounded, small]);
        CheckPair(candidate.GetProperty("deltaInX1Mm"), [0, original - rounded, 0], [0, rounded - original, 0]);
    }

    [Fact]
    public void XmlCandidatePreservesRepresentablePositions()
    {
        const double small = 0.0009765625;
        using var result = Localize(ZeroAngleSetup,
            """
            {"frame":"X1","units":"mm","lathe7":[0.0009765625,0,-0.0009765625],
            "axial11":[0.0009765625,-0.0009765625,0]}
            """);

        var candidate = result.RootElement.GetProperty("xmlCandidate");
        Assert.False(candidate.GetProperty("changed").GetBoolean());
        CheckPair(candidate.GetProperty("holderPositionsMm"), [0, small, small], [small, -small, 0]);
        CheckPair(candidate.GetProperty("reconstructedInX1Mm"), [small, 0, -small], [small, -small, 0]);
        CheckPair(candidate.GetProperty("deltaInX1Mm"), [0, 0, 0], [0, 0, 0]);
    }

    [Fact]
    public void FiniteDoublePositionOutsideSingleRangeHasNoXmlCandidate()
    {
        using var result = Localize(ZeroAngleSetup,
            """{"frame":"X1","units":"mm","lathe7":[1e40,-1,-2],"axial11":[-2,-1,-3]}""");

        var root = result.RootElement;
        CheckPair(root.GetProperty("holderPositionsMm"), [1, 2, 1e40], [1, 2, 3]);
        CheckPair(root.GetProperty("reconstructedInX1Mm"), [1e40, -1, -2], [-2, -1, -3]);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("xmlCandidate").ValueKind);
    }

    [Theory]
    [InlineData("1.0000000000000001")]
    [InlineData("1e-500")]
    public void RejectsRoundedPointCoordinates(string number)
    {
        for (int i = 0; i < 6; i++)
        {
            string[] values = ["3", "-1", "-2", "-2", "-1", "-3"];
            values[i] = number;
            CheckError(ZeroAngleSetup, $$"""
                {"frame":"X1","units":"mm","lathe7":[{{string.Join(",", values[..3])}}],
                 "axial11":[{{string.Join(",", values[3..])}}]}
                """, "SWISS_HOLDER_PRECISION");
        }
    }

    [Fact]
    public void ReorderedEquivalentNumbersMatchComputedPointLocalization()
    {
        using var result = Localize(ZeroAngleSetup, """
            {"axial11":[-20e-1,-1.00,-3],"lathe7":[-0.00e-25,-100e-3,-2],"units":"mm","frame":"X1"}
            """);
        using var setup = JsonDocument.Parse(ZeroAngleSetup);
        var points = new SwissTools.HolderPoints("X1", "mm", [0, -0.1, -2], [-2, -1, -3]);
        var computed = SwissTools.LocalizeHolderPoints(setup.RootElement, points, out var candidate);
        Assert.NotNull(candidate);
        Assert.True(JsonElement.DeepEquals(result.RootElement,
            JsonSerializer.SerializeToElement(computed, JsonSerializerOptions.Web)));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"frame":"X1","units":"inch","lathe7":[1e-500,-1,-2],"axial11":[-2,-1,-3]}""")]
    [InlineData("""{"frame":"X1","units":"mm","lathe7":[3,-1,-2]}""")]
    [InlineData("""{"frame":"X1","units":"mm","axial11":[-2,-1,-3]}""")]
    [InlineData("""{"units":"mm","lathe7":[3,-1,-2],"axial11":[-2,-1,-3]}""")]
    [InlineData("""{"frame":"X1","lathe7":[3,-1,-2],"axial11":[-2,-1,-3]}""")]
    [InlineData("""{"frame":"x1","units":"mm","lathe7":[3,-1,-2],"axial11":[-2,-1,-3]}""")]
    [InlineData("""{"frame":"X1","units":"inch","lathe7":[3,-1,-2],"axial11":[-2,-1,-3]}""")]
    [InlineData("""{"frame":"X1","units":"mm","lathe7":[3,-1],"axial11":[-2,-1,-3]}""")]
    [InlineData("""{"frame":"X1","units":"mm","lathe7":[3,-1,-2],"axial11":[-2,-1,-3,0]}""")]
    [InlineData("""{"frame":"X1","units":"mm","lathe7":[3,"-1",-2],"axial11":[-2,-1,-3]}""")]
    [InlineData("""{"frame":"X1","units":"mm","lathe7":[3,-1,-2],"axial11":null}""")]
    [InlineData("""{"frame":"X1","units":"mm","lathe7":[3,-1,-2],"axial11":[-2,-1,-3],"extra":0}""")]
    [InlineData("""{"frame":"X1","frame":"X1","units":"mm","lathe7":[3,-1,-2],"axial11":[-2,-1,-3]}""")]
    [InlineData("""{"frame":"X1","units":"mm","lathe7":[3,-1,-2],"lathe7":[3,-1,-2],"axial11":[-2,-1,-3]}""")]
    public void InvalidPointsReturnHolderFormatError(string points)
    {
        CheckError(ZeroAngleSetup, points, "SWISS_HOLDER_FORMAT");
    }

    [Theory]
    [InlineData("""{"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,0,0],"thicknessMm":1,"holderPositionsMm":null}""")]
    [InlineData("""{"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,0,0],"thicknessMm":1,"holderPositionsMm":{"lathe7":[1,2,3],"axial11":[1,2,3]}}""")]
    [InlineData("""{"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,0,0],"thicknessMm":1,"holderPositionsMm":null,"holderPositionsMm":null}""")]
    [InlineData("""{"initialDeg":0,"initialDeg":0,"designDeg":0,"centerInX1Mm":[0,0,0],"thicknessMm":1}""")]
    public void InvalidSetupReturnsManualBFormatError(string setup)
    {
        CheckError(setup, ValidPoints, "SWISS_B_FORMAT");
    }

    [Theory]
    [InlineData("""{"frame":"X1","units":"mm","lathe7":[1e999,-1,-2],"axial11":[-2,-1,-3]}""")]
    [InlineData("""{"frame":"X1","units":"mm","lathe7":[1e-500,-1,-2],"axial11":[-2,-1,1e999]}""")]
    [InlineData("""{"frame":"X1","units":"mm","lathe7":[3,-1,-2],"axial11":[-2,-1,-1e999]}""")]
    public void NonfinitePointsReturnHolderRangeError(string points)
    {
        CheckError(ZeroAngleSetup, points, "SWISS_HOLDER_RANGE");
    }

    [Fact]
    public void OverflowInInverseTranslationReturnsHolderRangeError()
    {
        CheckError(
            """{"initialDeg":0,"designDeg":0,"centerInX1Mm":[-1.7e308,0,0],"thicknessMm":1}""",
            """{"frame":"X1","units":"mm","lathe7":[3,-1,-2],"axial11":[1.7e308,-1,-3]}""",
            "SWISS_HOLDER_RANGE");
    }

    private static JsonDocument Localize(string setup, string points)
    {
        using var setupDocument = JsonDocument.Parse(setup);
        using var pointsDocument = JsonDocument.Parse(points);
        return JsonDocument.Parse(SwissTools.LocalizeSwissHolders(setupDocument.RootElement, pointsDocument.RootElement));
    }

    private static void CheckError(string setup, string points, string code)
    {
        using var setupDocument = JsonDocument.Parse(setup);
        using var pointsDocument = JsonDocument.Parse(points);
        var error = Assert.Throws<McpException>(() =>
            SwissTools.LocalizeSwissHolders(setupDocument.RootElement, pointsDocument.RootElement));
        Assert.Equal(code, error.Message);
    }

    private static double[] Translation(JsonElement matrix) =>
        [matrix[3].GetDouble(), matrix[7].GetDouble(), matrix[11].GetDouble()];

    private static void CheckPair(JsonElement pair, double[] lathe, double[] axial)
    {
        CheckPoint(pair.GetProperty("lathe7"), lathe);
        CheckPoint(pair.GetProperty("axial11"), axial);
    }

    private static void CheckPoint(JsonElement point, double[] expected)
    {
        Assert.Equal(3, point.GetArrayLength());
        for (var index = 0; index < expected.Length; index++)
            Assert.Equal(expected[index], point[index].GetDouble(), 10);
    }
}
