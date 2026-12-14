using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class SwissPlacementsTests
{
    private const string Identity = "[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]";
    private const string Part = """{"nodeId":"part1","branch":"fixed","matrixRowMajor":""" + Identity + "}";

    [Theory]
    [InlineData(90, 0, 90, 5, 13, -1, 1)]
    [InlineData(0, 90, -90, -9, -3, 1, -1)]
    public void RotatingPoseIsLeftMultipliedInX1WhileFixedPoseIsPreserved(
        int initial, int design, int effective, int y, int z, int yz, int zx)
    {
        const string poses = """
            {"frame":"X1","units":"mm","placements":[
                {"nodeId":"part2","branch":"rotating","matrixRowMajor":[0,-1,0,4,1,0,0,6,0,0,1,-2,0,0,0,1]},
                {"nodeId":"part1","branch":"fixed","matrixRowMajor":[0,0,1,-3,0,1,0,7,-1,0,0,2,0,0,0,1]}
            ]}
            """;

        using var result = Preview(poses, initial, design);
        var root = result.RootElement;
        Assert.Equal("mm.swiss-placements/1", root.GetProperty("schema").GetString());
        Assert.Equal("Type A (X2 - Y)", root.GetProperty("template").GetString());
        Assert.Equal("X1", root.GetProperty("frame").GetString());
        Assert.Equal("mm", root.GetProperty("units").GetString());
        Assert.Equal((double)effective, root.GetProperty("effectiveDeg").GetDouble());
        Assert.False(root.GetProperty("camVerified").GetBoolean());
        Assert.False(root.GetProperty("motionChecked").GetBoolean());
        Assert.False(root.GetProperty("chChecked").GetBoolean());

        Assert.Collection(root.GetProperty("placements").EnumerateArray(),
            rotating => AssertPlacement(rotating, "part2", "rotating",
                [0,-1,0,4, 0,0,yz,y, zx,0,0,z, 0,0,0,1]),
            fixedPart => AssertPlacement(fixedPart, "part1", "fixed",
                [0,0,1,-3, 0,1,0,7, -1,0,0,2, 0,0,0,1]));
    }

    [Fact]
    public void EqualAnglesPreserveTheNeutralRotatingPose()
    {
        const string part = """{"nodeId":"part1","branch":"rotating","matrixRowMajor":[0,0,1,-3,0,1,0,7,-1,0,0,2,0,0,0,1]}""";
        using var result = Preview(WithPlacements(part), initial: 45, design: 45);
        Assert.Equal(0d, result.RootElement.GetProperty("effectiveDeg").GetDouble());
        AssertPlacement(Assert.Single(result.RootElement.GetProperty("placements").EnumerateArray()),
            "part1", "rotating", [0,0,1,-3, 0,1,0,7, -1,0,0,2, 0,0,0,1]);
    }

    [Fact]
    public void PlacementCountAndNodeIdLengthCanReachTheirLimits()
    {
        var longestId = new string('a', 128);
        var parts = Enumerable.Range(1, 253).Select(index => Part.Replace("part1", $"node{index}"));
        var allParts = new[] { Part, Part.Replace("part1", "Part1") }
            .Concat(parts)
            .Append(Part.Replace("part1", longestId));
        using var result = Preview(WithPlacements(string.Join(",", allParts)));
        var placements = result.RootElement.GetProperty("placements");
        Assert.Equal(256, placements.GetArrayLength());
        Assert.Equal("part1", placements[0].GetProperty("nodeId").GetString());
        Assert.Equal("Part1", placements[1].GetProperty("nodeId").GetString());
        Assert.Equal(longestId, placements[255].GetProperty("nodeId").GetString());
    }

    [Fact]
    public void MoreThan256PlacementsAreRejected()
    {
        var parts = Enumerable.Range(1, 257).Select(index => Part.Replace("part1", $"node{index}"));
        AssertError("POSE_FORMAT", WithPlacements(string.Join(",", parts)));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"frame":"X1","units":"mm"}""")]
    [InlineData("""{"frame":"X1","units":"mm","placements":null}""")]
    [InlineData("""{"frame":"X1","units":"mm","placements":{}}""")]
    [InlineData("""{"frame":"X1","units":"mm","placements":[]}""")]
    [InlineData("""{"frame":"X1","units":"mm","placements":[null]}""")]
    [InlineData("""{"frame":"X1","units":"mm","placements":[{}]}""")]
    [InlineData("""{"frame":null,"units":"mm","placements":[""" + Part + "]}")]
    [InlineData("""{"frame":"X1","units":7,"placements":[""" + Part + "]}")]
    [InlineData("""{"frame":"X1","units":"mm","placements":[""" + Part + """],"extra":0}""")]
    [InlineData("""{"frame":"X1","frame":"X1","units":"mm","placements":[""" + Part + "]}")]
    public void InvalidPoseEnvelopeReturnsFormatError(string poses)
    {
        AssertError("POSE_FORMAT", poses);
    }

    [Theory]
    [InlineData("""{"nodeId":null,"branch":"fixed","matrixRowMajor":""" + Identity + "}")]
    [InlineData("""{"nodeId":"part1","branch":1,"matrixRowMajor":""" + Identity + "}")]
    [InlineData("""{"nodeId":"part1","branch":"fixed","matrixRowMajor":null}""")]
    [InlineData("""{"nodeId":"part1","branch":"fixed","matrixRowMajor":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,"1"]}""")]
    [InlineData("""{"nodeId":"part1","branch":"fixed","matrixRowMajor":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,null]}""")]
    [InlineData("""{"nodeId":"part1","branch":"fixed","matrixRowMajor":""" + Identity + ""","extra":0}""")]
    [InlineData("""{"nodeId":"part1","nodeId":"part2","branch":"fixed","matrixRowMajor":""" + Identity + "}")]
    public void InvalidPlacementShapeReturnsFormatError(string part)
    {
        AssertError("POSE_FORMAT", WithPlacements(part));
    }

    [Theory]
    [InlineData("x1", "mm", "POSE_FRAME")]
    [InlineData("X1", "inch", "POSE_UNITS")]
    public void FrameAndUnitsMustMatchExactly(string frame, string units, string code)
    {
        AssertError(code, $$"""{"frame":"{{frame}}","units":"{{units}}","placements":[{{Part}}]}""");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" part1")]
    [InlineData("part1 ")]
    [InlineData("part\t1")]
    [InlineData("part\u007f1")]
    public void InvalidNodeIdsAreRejected(string nodeId)
    {
        var part = Part.Replace("\"part1\"", JsonSerializer.Serialize(nodeId));
        AssertError("POSE_SOURCE", WithPlacements(part));
    }

    [Fact]
    public void NodeIdLongerThan128CharactersIsRejected()
    {
        AssertError("POSE_SOURCE", WithPlacements(Part.Replace("part1", new string('a', 129))));
    }

    [Fact]
    public void DuplicateNodeIdAcrossBranchesIsRejected()
    {
        AssertError("POSE_DUPLICATE", WithPlacements(Part + "," + Part.Replace("fixed", "rotating")));
    }

    [Theory]
    [InlineData("Fixed")]
    [InlineData("counter")]
    public void UnknownBranchIsRejected(string branch)
    {
        AssertError("SWISS_B_BRANCH", WithPlacements(Part.Replace("fixed", branch)));
    }

    [Theory]
    [InlineData("[1,2,3]")]
    [InlineData("[2,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]")]
    [InlineData("[1,0.5,0,0,0,1,0,0,0,0,1,0,0,0,0,1]")]
    [InlineData("[-1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]")]
    [InlineData("[1,0,0,0,0,1,0,0,0,0,1,0,0,0,1,1]")]
    [InlineData("[1,0,0,1e999,0,1,0,0,0,0,1,0,0,0,0,1]")]
    public void NonRigidOrNonFiniteMatricesAreRejected(string matrix)
    {
        AssertError("POSE_MATRIX", WithPlacements(Part.Replace(Identity, matrix)));
    }

    [Fact]
    public void RotatingPlacementOverflowReturnsMatrixError()
    {
        const string part = """{"nodeId":"part1","branch":"rotating","matrixRowMajor":[1,0,0,0,0,1,0,0,0,0,1,-1.7e308,0,0,0,1]}""";
        var setup = JsonSerializer.SerializeToElement(new
        {
            initialDeg = 90,
            designDeg = 0,
            centerInX1Mm = new[] { 0d, 0d, 1e307 },
            thicknessMm = 7
        });
        AssertError("POSE_MATRIX", WithPlacements(part), setup);
    }

    private static string WithPlacements(string parts) =>
        $$"""{"frame":"X1","units":"mm","placements":[{{parts}}]}""";

    private static JsonDocument Preview(string poses, int initial = 0, int design = 0)
    {
        using var input = JsonDocument.Parse(poses);
        return JsonDocument.Parse(SwissTools.PreviewSwissPlacements(Setup(initial, design), input.RootElement));
    }

    private static JsonElement Setup(int initial = 0, int design = 0) =>
        JsonSerializer.SerializeToElement(new
        {
            initialDeg = initial,
            designDeg = design,
            centerInX1Mm = new[] { 8, -2, 5 },
            thicknessMm = 7
        });

    private static void AssertError(string code, string poses, JsonElement? setup = null)
    {
        using var input = JsonDocument.Parse(poses);
        var error = Assert.Throws<McpException>(() =>
            SwissTools.PreviewSwissPlacements(setup ?? Setup(), input.RootElement));
        Assert.Equal(code, error.Message);
    }

    private static void AssertPlacement(JsonElement placement, string nodeId, string branch, double[] expected)
    {
        Assert.Equal(nodeId, placement.GetProperty("nodeId").GetString());
        Assert.Equal(branch, placement.GetProperty("branch").GetString());
        var matrix = placement.GetProperty("matrixRowMajor");
        Assert.Equal(16, matrix.GetArrayLength());
        for (var index = 0; index < expected.Length; index++)
        {
            var actual = matrix[index].GetDouble();
            Assert.True(Math.Abs(actual - expected[index]) <= 1e-8,
                $"{nodeId}[{index}] expected {expected[index]:R}, actual {actual:R}");
        }
    }
}
