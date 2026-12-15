using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class SwissManualHolderTests
{
    private const string SetupFields =
        """{"initialDeg":45.25,"designDeg":12.5,"centerInX1Mm":[-4.5,6.25,-8.75],"thicknessMm":23.75""";
    private const string CustomPositions = """{"lathe7":[4.25,-5.5,6.75],"axial11":[-7.125,8.25,-9.5]}""";

    [Theory]
    [InlineData(0, true)]
    [InlineData(-0.1, true)]
    [InlineData(0.0009765625, true)]
    [InlineData(-89.9990234375, false)]
    [InlineData(1e-50, false)]
    [InlineData(1e40, false)]
    [InlineData(double.NaN, false)]
    public void ChecksEveryHolderCoordinateAgainstSingleText(double value, bool expected)
    {
        for (int i = 0; i < 6; i++)
        {
            var positions = SwissTools.HolderPositions.Default;
            var point = i < 3 ? positions.Lathe7 : positions.Axial11;
            point[i % 3] = value;
            Assert.Equal(expected, SwissWorker.SupportedHolders(positions));
        }
    }

    [Theory]
    [InlineData("1.0000000000000001")]
    [InlineData("1e-500")]
    public void RejectsRoundedHolderCoordinates(string number)
    {
        for (int i = 0; i < 6; i++)
        {
            string[] values = ["1", "2", "3", "1", "2", "3"];
            values[i] = number;
            using var setup = ParsePositions($$"""
                {"lathe7":[{{string.Join(",", values[..3])}}],"axial11":[{{string.Join(",", values[3..])}}]}
                """);
            CheckError(setup.RootElement, "SWISS_HOLDER_PRECISION");
        }
    }

    [Fact]
    public void MissingPositionsMatchExplicitDefaults()
    {
        using var implicitSetup = JsonDocument.Parse(SetupFields + "}");
        using var explicitSetup = ParsePositions("""{"lathe7":[1,2,3],"axial11":[1,2,3]}""");
        var result = SwissTools.CalculateManualB(implicitSetup.RootElement);
        Assert.Equal(new double[] { 1, 2, 3 }, result.Holders.Lathe7);
        Assert.Equal(new double[] { 1, 2, 3 }, result.Holders.Axial11);
        Assert.Equal(SwissTools.PreviewSwissManualB(implicitSetup.RootElement),
            SwissTools.PreviewSwissManualB(explicitSetup.RootElement));
    }

    [Fact]
    public void CustomBlockPositionsMoveBothHoldersAndCounterSocket()
    {
        using var setup = ParsePositions(CustomPositions);
        var result = SwissTools.CalculateManualB(setup.RootElement);
        Assert.Equal(new double[] { 4.25, -5.5, 6.75 }, result.Holders.Lathe7);
        Assert.Equal(new double[] { -7.125, 8.25, -9.5 }, result.Holders.Axial11);

        using var preview = JsonDocument.Parse(SwissTools.PreviewSwissManualB(setup.RootElement));
        var root = preview.RootElement;
        const double cosine = 0.8410390129643924, sine = 0.5409744713679939;
        CheckMatrix(root.GetProperty("lathe7"), [0,0,1,6.75, -1,0,0,-4.25, 0,-1,0,5.5, 0,0,0,1]);
        CheckMatrix(root.GetProperty("axial11"),
            [0,-1,0,-12.75, -cosine,0,sine,7.103145489375351, -sine,0,-cosine,3.0943137316586924, 0,0,0,1]);
        CheckMatrix(root.GetProperty("predictedCounter11"),
            [-1,0,0,-12.75, 0,-cosine,-sine,19.95128918436521, 0,-sine,cosine,-16.88036282624563, 0,0,0,1]);
        Assert.False(root.TryGetProperty("holderPositionsMm", out _));
        Assert.False(root.TryGetProperty("holders", out _));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"lathe7":[1,2,3]}""")]
    [InlineData("""{"lathe7":[1,2,3],"axial11":null}""")]
    [InlineData("""{"lathe7":[1,2,3],"axial11":[1,2]}""")]
    [InlineData("""{"lathe7":[1,2,3],"axial11":[1,2,3,4]}""")]
    [InlineData("""{"lathe7":[1,2,3],"axial11":[1,null,3]}""")]
    [InlineData("""{"lathe7":["1",2,3],"axial11":[1,2,3]}""")]
    [InlineData("""{"lathe7":[1,2,3],"axial11":[1,2,3],"extra":0}""")]
    [InlineData("""{"lathe7":[1,2,3],"lathe7":[1,2,3],"axial11":[1,2,3]}""")]
    public void InvalidHolderPositionsReturnFormatError(string positions)
    {
        using var setup = ParsePositions(positions);
        CheckError(setup.RootElement, "SWISS_B_FORMAT");
    }

    [Fact]
    public void RepeatedPositionsPropertyReturnsFormatError()
    {
        using var setup = JsonDocument.Parse(
            SetupFields + ",\"holderPositionsMm\":" + CustomPositions + ",\"holderPositionsMm\":" + CustomPositions + "}");
        CheckError(setup.RootElement, "SWISS_B_FORMAT");
    }

    [Theory]
    [InlineData("""{"lathe7":[1e999,2,3],"axial11":[1,2,3]}""")]
    [InlineData("""{"lathe7":[1,2,3],"axial11":[1,2,-1e999]}""")]
    [InlineData("""{"lathe7":[1,2,3],"axial11":[-1.7e308,2,1.7e308]}""")]
    public void NonfinitePositionsOrCalculatedFramesReturnRangeError(string positions)
    {
        using var setup = ParsePositions(positions);
        CheckError(setup.RootElement, "SWISS_B_RANGE");
    }

    private static JsonDocument ParsePositions(string positions) =>
        JsonDocument.Parse(SetupFields + ",\"holderPositionsMm\":" + positions + "}");

    private static void CheckError(JsonElement setup, string code)
    {
        var error = Assert.Throws<McpException>(() => SwissTools.PreviewSwissManualB(setup));
        Assert.Equal(code, error.Message);
    }

    private static void CheckMatrix(JsonElement matrix, double[] expected)
    {
        Assert.Equal(expected.Length, matrix.GetArrayLength());
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], matrix[i].GetDouble(), 8);
    }
}
