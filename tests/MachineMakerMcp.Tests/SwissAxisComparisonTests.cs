using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class SwissAxisComparisonTests
{
    private const string B = """
        {"role":"B","parentRole":"X1","axis":"B","connection":"Rotary","directionInBaseAtHome":[0,0,-1],"units":"deg","min":-45,"max":90,"limitsEnabled":true,"control":"Manual"}
        """;
    private const string C2 = """
        {"role":"C2","parentRole":"Base","axis":"C2","connection":"Rotary","directionInBaseAtHome":[0,0,-1],"units":"deg","min":-180,"max":180,"limitsEnabled":false,"control":"Continues"}
        """;
    private const string X1 = """
        {"role":"X1","parentRole":"Base","axis":"X1","connection":"Linear","directionInBaseAtHome":[1,0,0],"units":"mm","min":-20,"max":100,"limitsEnabled":true,"control":"Continues"}
        """;
    private const string Y2 = """
        {"role":"Y2","parentRole":"Base","axis":"Y2","connection":"Linear","directionInBaseAtHome":[0,1,0],"units":"mm","min":-10,"max":80,"limitsEnabled":true,"control":"Continues"}
        """;

    [Fact]
    public void RepeatedAxisNamesAreValidOnlyForSkeletonComparison()
    {
        var repeated = C2.Replace("\"axis\":\"C2\"", "\"axis\":\"B\"");
        using var input = JsonDocument.Parse($"[{B},{repeated}]");
        Assert.False(SwissAxisComparison.Parse(input.RootElement).HasUniqueAxisNames);
        var error = Assert.Throws<McpException>(() => SwissAxisComparison.ParseXmlExpectations(input.RootElement));
        Assert.Equal("SWISS_EXPECTED_AXES_INVALID", error.Message);
        using var distinct = JsonDocument.Parse($"[{B},{C2}]");
        Assert.True(SwissAxisComparison.ParseXmlExpectations(distinct.RootElement).HasUniqueAxisNames);
    }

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
            .Replace("\"max\":90", "\"max\":60")
            .Replace("true", "false")
            .Replace("\"Manual\"", "\"Continues\"");

        var result = Compare(X1, changed, C2);

        Assert.False(result.GetProperty("matches").GetBoolean());
        AssertDifferences(result, [
            ("B", "axis", "\"Z\"", "\"B\""),
            ("B", "connection", "\"Linear\"", "\"Rotary\""),
            ("B", "units", "\"mm\"", "\"deg\""),
            ("B", "min", "-30", "-45"),
            ("B", "max", "60", "90"),
            ("B", "limitsEnabled", "false", "true"),
            ("B", "control", "\"Continues\"", "\"Manual\"")
        ]);
    }

    [Fact]
    public void ComparisonMatchesOptionalJointSettingsAcrossAxes()
    {
        var result = Compare(includeY2: true,
            WithJointFields(B, """ "home":45.25,"design":12.5 """),
            WithJointFields(C2, """ "scale":1,"inverted":true """),
            WithJointFields(Y2, """ "home":0,"design":0,"inverted":false """),
            X1);

        Assert.True(result.GetProperty("matches").GetBoolean());
        AssertDifferences(result, []);
    }

    [Fact]
    public void SharedHomeIsCheckedOncePerRoleEvenIfOmittedOrEqualToSpec()
    {
        var result = SharedHead(1001, -0.25, true);

        Assert.False(result.GetProperty("matches").GetBoolean());
        AssertDifferences(result, [
            ("X1", "homeAboveMax", "1000", "1001"),
            ("Y1", "homeBelowMin", "0", "-0.25")
        ]);
    }

    [Theory]
    [InlineData(0, 1000, true)]
    [InlineData(1000, 0, true)]
    [InlineData(1001, -0.25, false)]
    public void InclusiveOrDisabledHomeLimitsPreserveMatches(double x, double y, bool limits)
    {
        var result = SharedHead(x, y, limits);
        Assert.True(result.GetProperty("matches").GetBoolean());
        AssertDifferences(result, []);
    }

    private static JsonElement SharedHead(double x, double y, bool limits)
    {
        var root = new SwissChainNode(Guid.NewGuid().ToString(), "Base", null, "Unset", null, null);
        SwissChainNode Linear(string name, double home, double[] direction) =>
            new(Guid.NewGuid().ToString(), name, name, "Linear", null,
                new("mm", 0, 1000, limits, home, 0, 1, false, "Continues", direction));
        var y1 = Linear("Y1", y, [0, 1, 0]);
        var x1 = Linear("X1", x, [1, 0, 0]);
        var chains = new SwissChains([root, y1, x1], [root, y1, x1], [root], [root]);
        var rows = JsonSerializer.SerializeToElement(new object[]
        {
            new { role = "X1", parentRole = "Y1", axis = "X1", connection = "Linear",
                directionInBaseAtHome = new[] { 1, 0, 0 }, units = "mm", min = 0, max = 1000,
                limitsEnabled = limits, control = "Continues" },
            new { role = "Y1", parentRole = "Base", axis = "Y1", connection = "Linear",
                directionInBaseAtHome = new[] { 0, 1, 0 }, units = "mm", min = 0, max = 1000,
                limitsEnabled = limits, control = "Continues", home = y }
        });
        return JsonSerializer.SerializeToElement(SwissAxisComparison.Parse(rows).Compare(chains), JsonSerializerOptions.Web);
    }

    [Fact]
    public void RotaryHomeIsComparedToTheSpecifiedBoundAndExplicitHomeSeparately()
    {
        var result = Compare(C2, X1, WithJointFields(B.Replace("\"max\":90", "\"max\":45"), "\"home\":30"));
        Assert.False(result.GetProperty("matches").GetBoolean());
        AssertDifferences(result, [
            ("B", "max", "45", "90"),
            ("B", "home", "30", "45.25"),
            ("B", "homeAboveMax", "45", "45.25")
        ]);
    }

    [Fact]
    public void ComparisonReportsExactJointDifferencesWithUnchangedDirections()
    {
        var result = Compare(includeY2: true,
            WithJointFields(B, """ "home":45.25000000000001,"design":0 """),
            WithJointFields(C2, """ "scale":0,"inverted":false """),
            WithJointFields(Y2, """ "home":1,"inverted":true """),
            X1);

        Assert.False(result.GetProperty("matches").GetBoolean());
        AssertDifferences(result, [
            ("B", "home", "45.25000000000001", "45.25"),
            ("B", "design", "0", "12.5"),
            ("C2", "scale", "0", "1"),
            ("C2", "inverted", "false", "true"),
            ("Y2", "home", "1", "0"),
            ("Y2", "inverted", "true", "false")
        ]);
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 4)]
    public void SeparateY2PathIsComparedOnlyWhenRequested(bool requestY2, int count)
    {
        var result = Compare(includeY2: true, requestY2 ? [C2, B, Y2, X1] : [C2, B, X1]);

        Assert.True(result.GetProperty("matches").GetBoolean());
        Assert.Equal(count, result.GetProperty("actualCount").GetInt32());
        Assert.Equal(count, result.GetProperty("expectedCount").GetInt32());
        Assert.Empty(result.GetProperty("missingFromSpec").EnumerateArray());
        Assert.Empty(result.GetProperty("missingFromSkeleton").EnumerateArray());
        Assert.Empty(result.GetProperty("differences").EnumerateArray());
    }

    [Theory]
    [InlineData("directionInBaseAtHome", "[0,1,0]", "[0,-1,0]")]
    [InlineData("parentRole", "\"Base\"", "\"X1\"")]
    public void ComparisonReportsChangedY2Fields(string field, string actual, string expected)
    {
        var result = Compare(includeY2: true, B, C2, X1, Y2.Replace(actual, expected));

        Assert.False(result.GetProperty("matches").GetBoolean());
        AssertDifferences(result, [("Y2", field, expected, actual)]);
    }

    [Fact]
    public void RequestedY2IsMissingFromSkeletonWhenPathIsAbsent()
    {
        var result = Compare(B, C2, X1, Y2);

        Assert.False(result.GetProperty("matches").GetBoolean());
        Assert.Equal("Y2", Assert.Single(result.GetProperty("missingFromSkeleton").EnumerateArray()).GetString());
    }

    [Theory]
    [InlineData(B + "," + B, "", "")]
    [InlineData(null, ",\"control\":\"Manual\"", "")]
    [InlineData(null, "[0,0,-1]", "[0,0,-2]")]
    [InlineData(null, "\"min\":-45", "\"min\":91")]
    [InlineData(null, "\"control\":\"Manual\"", "\"control\":\"Manual\",\"extra\":0")]
    [InlineData(null, "\"limitsEnabled\":true", "\"limitsEnabled\":\"true\"")]
    [InlineData(null, "\"max\":90", "\"max\":\"90\"")]
    [InlineData(null, "[0,0,-1]", "[0,0,\"-1\"]")]
    public void InvalidSpecReturnsProtocolError(string? rows, string oldValue, string newValue)
    {
        using var input = JsonDocument.Parse($"[{rows ?? B.Replace(oldValue, newValue)}]");
        var error = Assert.Throws<McpException>(() => SwissAxisComparison.Parse(input.RootElement));

        Assert.Equal("SWISS_EXPECTED_AXES_INVALID", error.Message);
    }

    [Theory]
    [InlineData(""" "min":-45 """, """ "min":-45.000000000000001 """)]
    [InlineData(""" "max":90 """, """ "max":20.000000000000001 """)]
    [InlineData(null, """ "home":-1e-500 """)]
    [InlineData(null, """ "design":12.5000000000000001 """)]
    [InlineData(null, """ "scale":1.00000000000000001 """)]
    public void ExpectedJointNumbersRejectLostDecimalValues(string? original, string replacement)
    {
        var row = original is null ? WithJointFields(B, replacement) : B.Replace(original.Trim(), replacement.Trim());
        using var input = JsonDocument.Parse($"[{row}]");

        Assert.Equal("SWISS_EXPECTED_AXES_INVALID",
            Assert.Throws<McpException>(() => SwissAxisComparison.Parse(input.RootElement)).Message);
        Assert.Equal("SWISS_EXPECTED_AXES_INVALID",
            Assert.Throws<McpException>(() => SwissAxisComparison.ParseXmlExpectations(input.RootElement)).Message);
    }

    [Fact]
    public void ExpectedJointNumbersAcceptEquivalentDecimalSpellings()
    {
        var row = WithJointFields(
            B.Replace("\"min\":-45", """ "min":-45.000 """)
                .Replace("\"max\":90", """ "max":9.00e+1 """),
            """ "home":-0.0,"design":0.1,"scale":100e-2 """);
        using var input = JsonDocument.Parse($"[{row}]");

        Assert.True(SwissAxisComparison.Parse(input.RootElement).HasUniqueAxisNames);
        Assert.True(SwissAxisComparison.ParseXmlExpectations(input.RootElement).HasUniqueAxisNames);
    }

    [Theory]
    [InlineData(""" "home":null """)]
    [InlineData(""" "design":null """)]
    [InlineData(""" "scale":null """)]
    [InlineData(""" "inverted":null """)]
    [InlineData(""" "home":0,"home":1 """)]
    [InlineData(""" "Home":0 """)]
    [InlineData(""" "design":"12.5" """)]
    [InlineData(""" "scale":1e309 """)]
    [InlineData(""" "home":-1e309 """)]
    [InlineData(""" "inverted":"false" """)]
    [InlineData(""" "inverted":0 """)]
    public async Task InvalidOptionalJointSettingsFailBeforeReadingPackage(string fields)
    {
        using var input = JsonDocument.Parse($"[{WithJointFields(B, fields)}]");
        var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.AssembleSwissOsdPackage(
            "", "", default, default, default, expectedAxes: input.RootElement));

        Assert.Equal("SWISS_EXPECTED_AXES_INVALID", error.Message);
    }

    private static string WithJointFields(string row, string fields) => row[..^1] + "," + fields + "}";

    private static JsonElement Compare(params string[] rows) => Compare(includeY2: false, rows);

    private static JsonElement Compare(bool includeY2, params string[] rows)
    {
        var root = new SwissChainNode(Guid.NewGuid().ToString(), "Base", null, "Fixed", null, null);
        var holder = new SwissChainNode(Guid.NewGuid().ToString(), "ToolHolder", null, "Fixed", 11, null);
        var x1 = new SwissChainNode(Guid.NewGuid().ToString(), "X1", "X1", "Linear", null,
            new("mm", -20, 100, true, 0, 0, 1, false, "Continues", [1, 0, 0]));
        var b = new SwissChainNode(Guid.NewGuid().ToString(), "B", "B", "Rotary", null,
            new("deg", -45, 90, true, 45.25, 12.5, 1, false, "Manual", [0, 0, -1]));
        var c2 = new SwissChainNode(Guid.NewGuid().ToString(), "C2", "C2", "Rotary", null,
            new("deg", -180, 180, false, 0, 0, 1, true, "Continues", [0, 0, -1]));
        var y2 = new SwissChainNode(Guid.NewGuid().ToString(), "Y2", "Y2", "Linear", null,
            new("mm", -10, 80, true, 0, 0, 1, false, "Continues", [0, 1, 0]));
        var chains = new SwissChains([root, x1], [root, x1 with { }, b, holder], [root], [root, c2],
            Y2: includeY2 ? [root, y2] : null);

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
