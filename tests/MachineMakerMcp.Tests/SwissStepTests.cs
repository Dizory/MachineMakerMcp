using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class SwissStepTests
{
    private const string SourceSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ManifestSha256 = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
    private const string FixedBinding = """{"nodeId":"part1","branch":"fixed"}""";
    private const string RotatingBinding = """{"nodeId":"part2","branch":"rotating"}""";
    private const string ReversedBindings = "[" + RotatingBinding + "," + FixedBinding + "]";
    private const string Identity = "[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]";
    private const string AssemblyPose =
        """{"frame":"X1","units":"mm","matrixRowMajor":[0,-1,0,4,1,0,0,6,0,0,1,-2,0,0,0,1]}""";

    [Theory]
    [InlineData(90, 0, 90)]
    [InlineData(0, 90, -90)]
    [InlineData(0, 0, 0)]
    [InlineData(90, 90, 0)]
    public void AppliesAssemblyPoseThenRotatesAroundBInX1AndPreservesPartAndPointOrder(
        int initial, int design, int effective)
    {
        double[][] points = [[1, 2, 3], [-8, -4, 7], [0, 0, 0]];
        SwissTools.StepPart[] parts =
        [
            new("part1", "models/fixed.osd", new string('a', 64), points),
            new("part2", "models/rotating.osd", new string('b', 64), points)
        ];
        double[] neutralMatrix = [0,-1,0,4, 1,0,0,6, 0,0,1,-2, 0,0,0,1];
        double[][] neutralPoints = [[2, 7, 1], [8, -2, 5], [4, 6, -2]];
        var (rotatingMatrix, rotatingPoints) = effective switch
        {
            90 => (new double[] { 0,-1,0,4, 0,0,-1,5, 1,0,0,13, 0,0,0,1 },
                new double[][] { [2, 2, 14], [8, -2, 5], [4, 5, 13] }),
            -90 => (new double[] { 0,-1,0,4, 0,0,1,-9, -1,0,0,-3, 0,0,0,1 },
                new double[][] { [2, -6, -4], [8, -2, 5], [4, -9, -3] }),
            _ => (neutralMatrix, neutralPoints)
        };

        using var result = JsonDocument.Parse(Preview(AssemblyPose, ReversedBindings, parts, Setup(initial, design)));
        var root = result.RootElement;
        AssertFields(root, "schema", "template", "frame", "units", "sourceSha256", "manifestSha256",
            "effectiveDeg", "placements", "camVerified", "motionChecked", "chChecked");
        Assert.Equal("mm.swiss-step-placements/1", root.GetProperty("schema").GetString());
        Assert.Equal("Type A (X2 - Y)", root.GetProperty("template").GetString());
        Assert.Equal("X1", root.GetProperty("frame").GetString());
        Assert.Equal("mm", root.GetProperty("units").GetString());
        Assert.Equal(SourceSha256, root.GetProperty("sourceSha256").GetString());
        Assert.Equal(ManifestSha256, root.GetProperty("manifestSha256").GetString());
        Assert.Equal((double)effective, root.GetProperty("effectiveDeg").GetDouble());
        Assert.False(root.GetProperty("camVerified").GetBoolean());
        Assert.False(root.GetProperty("motionChecked").GetBoolean());
        Assert.False(root.GetProperty("chChecked").GetBoolean());
        Assert.Collection(root.GetProperty("placements").EnumerateArray(),
            fixedPart => AssertPlacement(fixedPart, parts[0], "fixed", neutralMatrix, neutralPoints),
            rotatingPart => AssertPlacement(rotatingPart, parts[1], "rotating", rotatingMatrix, rotatingPoints));
    }

    [Theory]
    [InlineData("null", "POSE_FORMAT")]
    [InlineData("[]", "POSE_FORMAT")]
    [InlineData("""{"frame":"X1","units":"mm"}""", "POSE_FORMAT")]
    [InlineData("""{"frame":1,"units":"mm","matrixRowMajor":""" + Identity + "}", "POSE_FORMAT")]
    [InlineData("""{"frame":"X1","units":null,"matrixRowMajor":""" + Identity + "}", "POSE_FORMAT")]
    [InlineData("""{"frame":"X1","units":"mm","matrixRowMajor":null}""", "POSE_FORMAT")]
    [InlineData("""{"frame":"X1","units":"mm","matrixRowMajor":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,"1"]}""", "POSE_FORMAT")]
    [InlineData("""{"frame":"X1","units":"mm","matrixRowMajor":""" + Identity + ""","extra":0}""", "POSE_FORMAT")]
    [InlineData("""{"frame":"X1","frame":"X1","units":"mm","matrixRowMajor":""" + Identity + "}", "POSE_FORMAT")]
    [InlineData("""{"frame":"x1","units":"mm","matrixRowMajor":""" + Identity + "}", "POSE_FRAME")]
    [InlineData("""{"frame":"X1","units":"inch","matrixRowMajor":""" + Identity + "}", "POSE_UNITS")]
    public void RejectsInvalidAssemblyPose(string pose, string code)
    {
        AssertError(code, pose, ReversedBindings);
    }

    [Theory]
    [InlineData("[1,0,0]")]
    [InlineData("[2,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]")]
    [InlineData("[1,0.5,0,0,0,1,0,0,0,0,1,0,0,0,0,1]")]
    [InlineData("[-1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]")]
    [InlineData("[1,0,0,0,0,1,0,0,0,0,1,0,0,0,1,1]")]
    [InlineData("[1,0,0,1e999,0,1,0,0,0,0,1,0,0,0,0,1]")]
    public void RejectsNonRigidOrNonFiniteAssemblyMatrix(string matrix)
    {
        AssertError("POSE_MATRIX", WithMatrix(matrix), ReversedBindings);
    }

    [Theory]
    [InlineData("null", "POSE_FORMAT")]
    [InlineData("{}", "POSE_FORMAT")]
    [InlineData("[null]", "POSE_FORMAT")]
    [InlineData("""[{"nodeId":"part1"}]""", "POSE_FORMAT")]
    [InlineData("""[{"nodeId":null,"branch":"fixed"}]""", "POSE_FORMAT")]
    [InlineData("""[{"nodeId":"part1","branch":1}]""", "POSE_FORMAT")]
    [InlineData("""[{"nodeId":"part1","branch":"fixed","extra":0}]""", "POSE_FORMAT")]
    [InlineData("""[{"nodeId":"part1","branch":"fixed","branch":"fixed"}]""", "POSE_FORMAT")]
    [InlineData("""[{"nodeId":"part1","branch":"Fixed"}]""", "SWISS_B_BRANCH")]
    [InlineData("""[{"nodeId":"Part1","branch":"fixed"}]""", "POSE_SOURCE")]
    [InlineData("[" + FixedBinding + """,{"nodeId":"part1","branch":"rotating"}]""", "POSE_DUPLICATE")]
    [InlineData("[" + FixedBinding + "]", "POSE_INCOMPLETE")]
    [InlineData("[]", "POSE_INCOMPLETE")]
    public void RejectsInvalidOrIncompleteBindings(string bindings, string code)
    {
        AssertError(code, AssemblyPose, bindings);
    }

    [Theory]
    [InlineData("fixed")]
    [InlineData("rotating")]
    public void RejectsPointThatOverflowsDespiteFiniteRigidPlacement(string branch)
    {
        var pose = WithMatrix("[1,0,0,1.7e308,0,1,0,0,0,0,1,0,0,0,0,1]");
        var bindings = $$"""[{"nodeId":"part1","branch":"{{branch}}"}]""";
        SwissTools.StepPart[] parts = [new("part1", "models/fixed.osd", new string('a', 64), [[1.7e308, 0, 0]])];
        AssertError("POSE_MATRIX", pose, bindings, parts, Setup(initial: 90));
    }

    [Fact]
    public void RejectsPointThatOverflowsOnlyAfterApplyingB()
    {
        SwissTools.StepPart[] parts =
        [
            new("part2", "models/rotating.osd", new string('b', 64), [[0, 0, -1.7e308]])
        ];
        AssertError("POSE_MATRIX", WithMatrix(Identity), "[" + RotatingBinding + "]",
            parts, Setup(initial: 90, center: [0d, 0d, 1e307]));
    }

    [Fact]
    public void ValidatesManualBSetup()
    {
        AssertError("SWISS_B_RANGE", AssemblyPose, ReversedBindings, setup: Setup(initial: 91));
    }

    private static string WithMatrix(string matrix) =>
        $$"""{"frame":"X1","units":"mm","matrixRowMajor":{{matrix}}}""";

    private static JsonElement Setup(int initial = 0, int design = 0, double[]? center = null) =>
        JsonSerializer.SerializeToElement(new
        {
            initialDeg = initial,
            designDeg = design,
            centerInX1Mm = center ?? [8d, -2d, 5d],
            thicknessMm = 7
        });

    private static string Preview(string pose, string bindings, SwissTools.StepPart[] parts, JsonElement setup)
    {
        using var poseDocument = JsonDocument.Parse(pose);
        using var bindingsDocument = JsonDocument.Parse(bindings);
        return SwissTools.PreviewStep(setup, poseDocument.RootElement, bindingsDocument.RootElement,
            SourceSha256, ManifestSha256, parts);
    }

    private static void AssertError(string code, string pose, string bindings,
        SwissTools.StepPart[]? parts = null, JsonElement? setup = null)
    {
        parts ??=
        [
            new("part1", "models/fixed.osd", new string('a', 64), [[0, 0, 0]]),
            new("part2", "models/rotating.osd", new string('b', 64), [[0, 0, 0]])
        ];
        var error = Assert.Throws<McpException>(() => Preview(pose, bindings, parts, setup ?? Setup()));
        Assert.Equal(code, error.Message);
    }

    private static void AssertPlacement(JsonElement actual, SwissTools.StepPart part, string branch,
        double[] matrix, double[][] points)
    {
        AssertFields(actual, "nodeId", "model", "sha256", "branch", "matrixRowMajor", "points");
        Assert.Equal(part.NodeId, actual.GetProperty("nodeId").GetString());
        Assert.Equal(part.Model, actual.GetProperty("model").GetString());
        Assert.Equal(part.Sha256, actual.GetProperty("sha256").GetString());
        Assert.Equal(branch, actual.GetProperty("branch").GetString());
        AssertCoordinates(matrix, actual.GetProperty("matrixRowMajor"));
        var actualPoints = actual.GetProperty("points");
        Assert.Equal(points.Length, actualPoints.GetArrayLength());
        for (var index = 0; index < points.Length; index++)
            AssertCoordinates(points[index], actualPoints[index]);
    }

    private static void AssertFields(JsonElement element, params string[] names) =>
        Assert.Equal(names.Order(StringComparer.Ordinal),
            element.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));

    private static void AssertCoordinates(double[] expected, JsonElement actual)
    {
        Assert.Equal(expected.Length, actual.GetArrayLength());
        for (var index = 0; index < expected.Length; index++)
            Assert.Equal(expected[index], actual[index].GetDouble(), precision: 8);
    }
}
