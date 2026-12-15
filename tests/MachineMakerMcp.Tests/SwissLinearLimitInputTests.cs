using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissLinearLimitInputTests
{
    private static SwissLinearLimits Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return SwissLinearLimits.Parse(document.RootElement);
    }

    [Theory]
    [InlineData("""[{"role":"B","min":0,"max":90}]""", "SWISS_LINEAR_LIMITS_INVALID")]
    [InlineData("""[{"role":"X1","min":0.5,"max":15}]""", "SWISS_LINEAR_LIMITS_INVALID")]
    [InlineData("""[{"role":"Z2","min":-0.1,"max":20}]""", "SWISS_LINEAR_LIMITS_PRECISION")]
    public async Task AssemblyValidatesExplicitTravelBeforeOpeningThePackage(string input, string code)
    {
        using var request = JsonDocument.Parse(input);
        var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.AssembleSwissOsdPackage(
            "", "", default, default, default, linearLimitsMm: request.RootElement));
        Assert.Equal(code, error.Message);
    }

    [Fact]
    public void AllowsAllSixRolesInAnyOrderWithZeroOnEitherBoundary()
    {
        var plan = Parse("""
            [{"role":"Y2","min":-2.125,"max":0},{"role":"Z1","min":0,"max":500},
             {"role":"X2","min":-1e9,"max":1e9},{"role":"X1","min":-0.125,"max":0.001953125},
             {"role":"Y1","min":-25,"max":25},{"role":"Z2","min":-125,"max":37.5}]
            """);
        Assert.True(plan.IncludesY2);
        Assert.False(Parse("""[{"role":"X2","min":-0.0E-25,"max":50}]""").IncludesY2);
        Assert.False(Parse("""[{"role":"Z1","min":-20200e-2,"max":2.0000000000000000000000e1}]""").IncludesY2);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("[null]")]
    [InlineData("""[{"role":"X1","min":-1}]""")]
    [InlineData("""[{"role":"X1","min":-1,"max":null}]""")]
    [InlineData("""[{"role":"X1","min":"-1","max":1}]""")]
    [InlineData("""[{"role":"X1","min":0,"max":1,"home":0}]""")]
    [InlineData("""[{"role":"X1","min":0,"max":1,"max":2}]""")]
    [InlineData("""[{"role":"X1","min":0,"max":1},{"role":"X1","min":0,"max":1}]""")]
    public void RequiresStrictRowsAndUniqueRoles(string json) =>
        Assert.Equal("SWISS_LINEAR_LIMITS_INVALID", Assert.Throws<McpException>(() => Parse(json)).Message);

    [Theory]
    [InlineData("B", 0, 90)]
    [InlineData("C1", -180, 180)]
    [InlineData("C2", -180, 180)]
    [InlineData("x1", 0, 1)]
    [InlineData("X1", 10, -5)]
    [InlineData("Y2", -10, -5)]
    [InlineData("Z2", 1, 5)]
    [InlineData("Y1", -1000000064, 0)]
    [InlineData("Z1", 0, 1000000064)]
    public void RejectsWrongRoleOrRange(string role, double min, double max)
    {
        string json = JsonSerializer.Serialize(new[] { new { role, min, max } });
        Assert.Equal("SWISS_LINEAR_LIMITS_INVALID", Assert.Throws<McpException>(() => Parse(json)).Message);
    }

    [Theory]
    [InlineData("0.1")]            // Single rounding
    [InlineData("0.0009765625")]   // MachineCore writes zero
    [InlineData("89.9990234375")]  // Single text shortens the value
    [InlineData("1e-500")]         // underflow on the way to Double
    [InlineData("20.000000000000001")] // rounds to 20 before the check for Single
    [InlineData("19999999999999999999999999999999e-30")]
    [InlineData("1000000000.00000001")]
    public void RejectsLossOnEitherBoundary(string value)
    {
        foreach (var (min, max) in new[] { ("-" + value, "20"), ("-10", value) })
        {
            string json = $$"""[{"role":"Z2","min":{{min}},"max":{{max}}}]""";
            Assert.Equal("SWISS_LINEAR_LIMITS_PRECISION", Assert.Throws<McpException>(() => Parse(json)).Message);
        }
    }
}
