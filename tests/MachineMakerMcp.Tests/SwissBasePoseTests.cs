using System.Text.Json;

namespace MachineMakerMcp.Tests;

public class SwissBasePoseTests
{
    [Theory]
    [InlineData(-2, -3, 30, 23)]
    [InlineData(5, 7, 20, 30)]
    [InlineData(11, 19, 8, 36)]
    public void BasePoseComposesManualBFramesAtAbsoluteAxisPositions(
        double x1Mm, double y1Mm, double baseX, double baseY)
    {
        var setup = ManualBSetup();
        var input = JsonSerializer.SerializeToElement(new
        {
            frame = "Base",
            units = "mm",
            x1ToBaseAtHome = new[]
            {
                0, -1, 0, 20,
                1, 0, 0, 30,
                0, 0, 1, 40,
                0, 0, 0, 1
            },
            x1Mm,
            y1Mm,
            expectedAxes = new[]
            {
                LinearAxis("Y1", "Base", [-1, 0, 0], -3, 19, 7, 8),
                LinearAxis("X1", "Y1", [0, 1, 0], -2, 11, 5, 6)
            }
        });

        using var baseline = JsonDocument.Parse(SwissTools.PreviewSwissManualB(setup));
        using var preview = JsonDocument.Parse(SwissTools.PreviewSwissManualB(setup, input));
        var root = preview.RootElement;
        var pose = root.GetProperty("basePose");
        Assert.Equal("Base", pose.GetProperty("frame").GetString());
        Assert.Equal("mm", pose.GetProperty("units").GetString());
        Assert.False(pose.GetProperty("camVerified").GetBoolean());
        Assert.False(pose.GetProperty("motionChecked").GetBoolean());
        Assert.Equal(45d, root.GetProperty("effectiveDeg").GetDouble());

        // The home basis maps an X1 point (x, y, z) to (-y, x, z) plus the translated origin.
        // Both sine and cosine of the effective B angle (65 - 20 degrees) are sqrt(1/2).
        const double diagonal = 0.7071067811865475;
        AssertMatrix(pose, "x1ToBase",
        [
            0, -1, 0, baseX,
            1, 0, 0, baseY,
            0, 0, 1, 40,
            0, 0, 0, 1
        ]);
        AssertMatrix(pose, "axisBToBase",
        [
            -diagonal, -diagonal, 0, baseX + 2,
            0, 0, 1, baseY + 8,
            -diagonal, diagonal, 0, 45,
            0, 0, 0, 1
        ]);
        AssertMatrix(pose, "lathe7ToBase",
        [
            1, 0, 0, baseX + 1,
            0, 0, 1, baseY + 3,
            0, -1, 0, 38,
            0, 0, 0, 1
        ]);
        AssertMatrix(pose, "axial11ToBase",
        [
            diagonal, 0, -diagonal, baseX + 2 - 2 * diagonal,
            0, -1, 0, baseY + 6,
            -diagonal, 0, -diagonal, 45 - 4 * diagonal,
            0, 0, 0, 1
        ]);

        var previousFields = baseline.RootElement.EnumerateObject().ToArray();
        Assert.Equal(previousFields.Length + 1, root.EnumerateObject().Count());
        foreach (var field in previousFields)
            Assert.True(JsonElement.DeepEquals(field.Value, root.GetProperty(field.Name)), field.Name);
    }

    [Fact]
    public void OmittingBasePoseKeepsTheOriginalResponseFields()
    {
        using var preview = JsonDocument.Parse(SwissTools.PreviewSwissManualB(ManualBSetup()));
        var root = preview.RootElement;
        string[] fields =
        [
            "axial11", "axisB", "camVerified", "chChecked", "effectiveDeg", "fixedTransform",
            "frame", "lathe7", "motionChecked", "predictedCounter11", "rotatingTransform",
            "schema", "template", "units"
        ];
        Assert.Equal(fields, root.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("mm.swiss-manual-b/1", root.GetProperty("schema").GetString());
        Assert.Equal("X1", root.GetProperty("frame").GetString());
    }

    private static JsonElement ManualBSetup() => JsonSerializer.SerializeToElement(new
    {
        initialDeg = 65,
        designDeg = 20,
        centerInX1Mm = new[] { 8, -2, 5 },
        thicknessMm = 7
    });

    private static object LinearAxis(
        string axis, string parentRole, double[] direction, double min, double max, double home, double design) => new
    {
        role = axis,
        parentRole,
        axis,
        connection = "Linear",
        directionInBaseAtHome = direction,
        units = "mm",
        min,
        max,
        limitsEnabled = true,
        control = "Continues",
        home,
        design,
        scale = 1,
        inverted = false
    };

    private static void AssertMatrix(JsonElement result, string name, double[] expected)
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
