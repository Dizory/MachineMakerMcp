using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class SwissAxisComparisonTests
{
    private const string B = """
        {"role":"B","parentRole":"X1","axis":"B","connection":"Rotary","directionInBaseAtHome":[0,0,-1],"units":"deg","min":-45,"max":45,"limitsEnabled":true,"control":"Manual"}
        """;
    private const string C2 = """
        {"role":"C2","parentRole":"Base","axis":"C2","connection":"Rotary","directionInBaseAtHome":[0,0,-1],"units":"deg","min":-180,"max":180,"limitsEnabled":false,"control":"Continues"}
        """;
    private const string X1 = """
        {"role":"X1","parentRole":"Base","axis":"X1","connection":"Linear","directionInBaseAtHome":[1,0,0],"units":"mm","min":-20,"max":100,"limitsEnabled":true,"control":"Continues"}
        """;

    [Fact]
    public void ReorderedSpecMatchesUniqueMovingNodesAcrossPaths()
    {
        var result = Compare(C2, B, X1);

        Assert.True(result.GetProperty("matches").GetBoolean());
        Assert.Equal(3, result.GetProperty("actualCount").GetInt32());
        Assert.Equal(3, result.GetProperty("expectedCount").GetInt32());
        Assert.Empty(result.GetProperty("missingFromSpec").EnumerateArray());
        Assert.Empty(result.GetProperty("missingFromSkeleton").EnumerateArray());
        Assert.Empty(result.GetProperty("differences").EnumerateArray());
    }

    [Fact]
    public void ComparisonReportsMissingRolesAndBothValuesForChangedFields()
    {
        var result = Compare(
            B.Replace("\"parentRole\":\"X1\"", "\"parentRole\":\"Base\""),
            C2.Replace("[0,0,-1]", "[0,0,1]"),
            X1.Replace("\"X1\"", "\"Y\""));

        Assert.False(result.GetProperty("matches").GetBoolean());
        Assert.Equal("X1", Assert.Single(result.GetProperty("missingFromSpec").EnumerateArray()).GetString());
        Assert.Equal("Y", Assert.Single(result.GetProperty("missingFromSkeleton").EnumerateArray()).GetString());
        AssertDifferences(result, [
            ("B", "parentRole", "\"Base\"", "\"X1\""),
            ("C2", "directionInBaseAtHome", "[0,0,1]", "[0,0,-1]")
        ]);
    }

    [Fact]
    public void ComparisonReportsChangesToAxisConnectionAndJointSettings()
    {
        var changed = B.Replace("\"axis\":\"B\"", "\"axis\":\"Z\"")
            .Replace("\"Rotary\"", "\"Linear\"")
            .Replace("\"deg\"", "\"mm\"")
            .Replace("-45", "-30")
            .Replace("\"max\":45", "\"max\":60")
            .Replace("true", "false")
            .Replace("\"Manual\"", "\"Continues\"");

        var result = Compare(X1, changed, C2);

        Assert.False(result.GetProperty("matches").GetBoolean());
        AssertDifferences(result, [
            ("B", "axis", "\"Z\"", "\"B\""),
            ("B", "connection", "\"Linear\"", "\"Rotary\""),
            ("B", "units", "\"mm\"", "\"deg\""),
            ("B", "min", "-30", "-45"),
            ("B", "max", "60", "45"),
            ("B", "limitsEnabled", "false", "true"),
            ("B", "control", "\"Continues\"", "\"Manual\"")
        ]);
    }

    [Theory]
    [InlineData(B + "," + B, "", "")]
    [InlineData(null, ",\"control\":\"Manual\"", "")]
    [InlineData(null, "[0,0,-1]", "[0,0,-2]")]
    [InlineData(null, "\"min\":-45", "\"min\":46")]
    [InlineData(null, "\"control\":\"Manual\"", "\"control\":\"Manual\",\"extra\":0")]
    [InlineData(null, "\"limitsEnabled\":true", "\"limitsEnabled\":\"true\"")]
    [InlineData(null, "\"max\":45", "\"max\":\"45\"")]
    [InlineData(null, "[0,0,-1]", "[0,0,\"-1\"]")]
    public void InvalidSpecReturnsProtocolError(string? rows, string oldValue, string newValue)
    {
        using var input = JsonDocument.Parse($"[{rows ?? B.Replace(oldValue, newValue)}]");
        var error = Assert.Throws<McpException>(() => SwissAxisComparison.Parse(input.RootElement));

        Assert.Equal("SWISS_EXPECTED_AXES_INVALID", error.Message);
    }

    private static JsonElement Compare(params string[] rows)
    {
        var root = new SwissChainNode(Guid.NewGuid().ToString(), "Base", null, "Fixed", null, null);
        var holder = new SwissChainNode(Guid.NewGuid().ToString(), "ToolHolder", null, "Fixed", 11, null);
        var x1 = new SwissChainNode(Guid.NewGuid().ToString(), "X1", "X1", "Linear", null,
            new("mm", -20, 100, true, 0, 0, 1, false, "Continues", [1, 0, 0]));
        var b = new SwissChainNode(Guid.NewGuid().ToString(), "B", "B", "Rotary", null,
            new("deg", -45, 45, true, 0, 0, 1, false, "Manual", [0, 0, -1]));
        var c2 = new SwissChainNode(Guid.NewGuid().ToString(), "C2", "C2", "Rotary", null,
            new("deg", -180, 180, false, 0, 0, 1, false, "Continues", [0, 0, -1]));
        var chains = new SwissChains([root, x1], [root, x1 with { }, b, holder], [root], [root, c2]);

        using var input = JsonDocument.Parse($"[{string.Join(",", rows)}]");
        var comparison = SwissAxisComparison.Parse(input.RootElement);
        return JsonSerializer.SerializeToElement(comparison.Compare(chains), JsonSerializerOptions.Web);
    }

    private static void AssertDifferences(JsonElement result,
        (string Role, string Field, string Expected, string Actual)[] expected)
    {
        var differences = result.GetProperty("differences").EnumerateArray().ToDictionary(
            change => (change.GetProperty("role").GetString(), change.GetProperty("field").GetString()));
        Assert.Equal(expected.Length, differences.Count);
        foreach (var (role, field, expectedValue, actualValue) in expected)
        {
            Assert.True(differences.TryGetValue((role, field), out var difference), $"Missing difference for {role}.{field}");
            AssertJsonValue(expectedValue, difference.GetProperty("expected"));
            AssertJsonValue(actualValue, difference.GetProperty("actual"));
        }
    }

    private static void AssertJsonValue(string expected, JsonElement actual)
    {
        using var expectedJson = JsonDocument.Parse(expected);
        Assert.True(JsonElement.DeepEquals(expectedJson.RootElement, actual),
            $"Expected {expected}, got {actual.GetRawText()}.");
    }
}
