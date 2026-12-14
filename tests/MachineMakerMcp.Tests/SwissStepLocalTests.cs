using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class SwissStepLocalTests
{
    private const string SourceSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ManifestSha256 = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
    private const string FixedBinding = """{"nodeId":"part1","branch":"fixed"}""";
    private const string RotatingBinding = """{"nodeId":"part2","branch":"rotating"}""";
    private const string ReversedBindings = "[" + RotatingBinding + "," + FixedBinding + "]";
    private const string AssemblyPose =
        """{"frame":"X1","units":"mm","matrixRowMajor":[0,-1,0,8.5,1,0,0,-17.25,0,0,1,32.75,0,0,0,1]}""";

    [Theory]
    [InlineData(0, 0, 12.5, -25.25, 37.75, 5, 8, -4)]
    [InlineData(90, 0, 12.5, -25.25, 37.75, 5, 8, -4)]
    [InlineData(0, 90, 12.5, -25.25, 37.75, 5, 8, -4)]
    [InlineData(70, 25, -4, 6, 2, -30.75, -23.25, 12.5)]
    public void ReturnsParentFramesAndAngleIndependentLocalPosesInPartOrder(
        int initial, int design, double x, double y, double z, double localX, double localY, double localZ)
    {
        var parts = CreateParts();
        using var result = JsonDocument.Parse(Localize(AssemblyPose, ReversedBindings, parts,
            Setup(initial, design, [x, y, z])));
        var root = result.RootElement;
        AssertFields(root, "schema", "template", "units", "sourceSha256", "manifestSha256",
            "effectiveDeg", "placements", "camVerified", "motionChecked", "chChecked");
        Assert.Equal("mm.swiss-step-local/1", root.GetProperty("schema").GetString());
        Assert.Equal("Type A (X2 - Y)", root.GetProperty("template").GetString());
        Assert.Equal("mm", root.GetProperty("units").GetString());
        Assert.Equal(SourceSha256, root.GetProperty("sourceSha256").GetString());
        Assert.Equal(ManifestSha256, root.GetProperty("manifestSha256").GetString());
        Assert.Equal((double)(initial - design), root.GetProperty("effectiveDeg").GetDouble());
        Assert.False(root.GetProperty("camVerified").GetBoolean());
        Assert.False(root.GetProperty("motionChecked").GetBoolean());
        Assert.False(root.GetProperty("chChecked").GetBoolean());

        var (sin, cos) = Math.SinCos((initial - design) * Math.PI / 180);
        Assert.Collection(root.GetProperty("placements").EnumerateArray(),
            fixedPart => AssertPlacement(fixedPart, parts[0], "fixed", "AxisX1",
                [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
                [0, -1, 0, 8.5, 1, 0, 0, -17.25, 0, 0, 1, 32.75, 0, 0, 0, 1]),
            rotatingPart => AssertPlacement(rotatingPart, parts[1], "rotating", "AxisB",
                [0, 0, 1, x, sin, cos, 0, y, -cos, sin, 0, z, 0, 0, 0, 1],
                [0, 0, -1, localX, 1, 0, 0, localY, 0, -1, 0, localZ, 0, 0, 0, 1]));
    }

    [Theory]
    [InlineData("null", ReversedBindings, "POSE_FORMAT")]
    [InlineData(AssemblyPose, "{}", "POSE_FORMAT")]
    [InlineData(AssemblyPose, "[null]", "POSE_FORMAT")]
    [InlineData(AssemblyPose, """[{"nodeId":"part1","branch":"fixed","extra":0}]""", "POSE_FORMAT")]
    [InlineData(AssemblyPose, """[{"nodeId":"part1","branch":"fixed","branch":"fixed"}]""", "POSE_FORMAT")]
    [InlineData("""{"frame":"x1","units":"mm","matrixRowMajor":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]}""",
        ReversedBindings, "POSE_FRAME")]
    [InlineData("""{"frame":"X1","units":"inch","matrixRowMajor":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]}""",
        ReversedBindings, "POSE_UNITS")]
    [InlineData("""{"frame":"X1","units":"mm","matrixRowMajor":[2,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]}""",
        ReversedBindings, "POSE_MATRIX")]
    [InlineData(AssemblyPose, """[{"nodeId":"part1","branch":"Fixed"}]""", "SWISS_B_BRANCH")]
    [InlineData(AssemblyPose, """[{"nodeId":"Part1","branch":"fixed"}]""", "POSE_SOURCE")]
    [InlineData(AssemblyPose, "[" + FixedBinding + "," + FixedBinding + "]", "POSE_DUPLICATE")]
    [InlineData(AssemblyPose, "[" + FixedBinding + "]", "POSE_INCOMPLETE")]
    public void RejectsInvalidPoseAndBindings(string pose, string bindings, string expectedCode)
    {
        AssertError(expectedCode, pose, bindings, CreateParts(), Setup());
    }

    [Fact]
    public void RejectsManualBAngleOutsideItsRange()
    {
        AssertError("SWISS_B_RANGE", AssemblyPose, ReversedBindings, CreateParts(), Setup(initial: 91));
    }

    [Fact]
    public void RejectsOverflowInRotatingLocalMatrixAtNeutralAngle()
    {
        const string pose =
            """{"frame":"X1","units":"mm","matrixRowMajor":[1,0,0,1.7e308,0,1,0,0,0,0,1,0,0,0,0,1]}""";
        SwissTools.StepPart[] parts =
        [
            new("part2", "models/rotating.osd", new string('b', 64), [[0, 0, 0]])
        ];
        AssertError("POSE_MATRIX", pose, "[" + RotatingBinding + "]", parts,
            Setup(center: [-1e307, 0, 0]));
    }

    private static SwissTools.StepPart[] CreateParts() =>
    [
        new("part1", "models/fixed.osd", new string('a', 64), [[1, 2, 3]]),
        new("part2", "models/rotating.osd", new string('b', 64), [[1, 2, 3]])
    ];

    private static JsonElement Setup(int initial = 0, int design = 0, double[]? center = null) =>
        JsonSerializer.SerializeToElement(new
        {
            initialDeg = initial,
            designDeg = design,
            centerInX1Mm = center ?? [12.5, -25.25, 37.75],
            thicknessMm = 7
        });

    private static string Localize(string pose, string bindings, SwissTools.StepPart[] parts, JsonElement setup)
    {
        using var poseDocument = JsonDocument.Parse(pose);
        using var bindingsDocument = JsonDocument.Parse(bindings);
        return SwissTools.LocalizeStep(setup, poseDocument.RootElement, bindingsDocument.RootElement,
            SourceSha256, ManifestSha256, parts);
    }

    private static void AssertError(string code, string pose, string bindings, SwissTools.StepPart[] parts,
        JsonElement setup)
    {
        var error = Assert.Throws<McpException>(() => Localize(pose, bindings, parts, setup));
        Assert.Equal(code, error.Message);
    }

    private static void AssertPlacement(JsonElement actual, SwissTools.StepPart part, string branch,
        string parentId, double[] parentToX1, double[] localMatrix)
    {
        AssertFields(actual, "nodeId", "model", "sha256", "branch", "parentId", "parentToX1RowMajor",
            "localMatrixRowMajor");
        Assert.Equal(part.NodeId, actual.GetProperty("nodeId").GetString());
        Assert.Equal(part.Model, actual.GetProperty("model").GetString());
        Assert.Equal(part.Sha256, actual.GetProperty("sha256").GetString());
        Assert.Equal(branch, actual.GetProperty("branch").GetString());
        Assert.Equal(parentId, actual.GetProperty("parentId").GetString());
        AssertMatrix(parentToX1, actual.GetProperty("parentToX1RowMajor"));
        AssertMatrix(localMatrix, actual.GetProperty("localMatrixRowMajor"));
    }

    private static void AssertFields(JsonElement element, params string[] names) =>
        Assert.Equal(names.Order(StringComparer.Ordinal),
            element.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));

    private static void AssertMatrix(double[] expected, JsonElement actual)
    {
        Assert.Equal(expected.Length, actual.GetArrayLength());
        for (var index = 0; index < expected.Length; index++)
            Assert.Equal(expected[index], actual[index].GetDouble(), precision: 8);
    }
}
