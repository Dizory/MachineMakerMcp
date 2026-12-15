using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissLinearLimitChainTests
{
    private static readonly string[] AllRoles = ["X1", "Y1", "Z1", "X2", "Y2", "Z2"];

    [Fact]
    public void AcceptsAllSixRolesWithIndependentY2() => Plan(AllRoles).VerifyChains(Chains());

    [Fact]
    public void ChecksToolChangeAgainstEachEffectiveJointIncludingEndpoints()
    {
        var chains = Chains();
        Assert.Equal(["X1", "Z2"], SwissToolChange.Template.OutsideLimits(chains));
        var setup = SwissToolChange.Parse(JsonSerializer.SerializeToElement(
            new { x1 = -10.125, z1 = 60.75, z2 = 121.5 }));
        Assert.Equal("X1(-10.125) Z1(60.75) Z2(121.5)", setup.State);
        Assert.Empty(setup.OutsideLimits(chains));
        Assert.Equal(["Z1"], (setup with { Z1 = -30.376m }).OutsideLimits(chains));
        Assert.Equal(["Z2"], (setup with { Z2 = 121.501m }).OutsideLimits(chains));
        Assert.Equal(["Z2"], (setup with { Z2 = 121.500000000000000001m }).OutsideLimits(chains));
    }

    [Theory]
    [InlineData("""{"x1":0,"z1":0}""")]
    [InlineData("""{"x1":0,"z1":0,"z2":"200"}""")]
    [InlineData("""{"x1":0,"z1":0,"z2":0,"b":90}""")]
    [InlineData("""{"x1":0,"z1":0,"z2":0,"z2":10}""")]
    [InlineData("""{"x1":0,"z1":1e-500,"z2":0}""")]
    [InlineData("""{"x1":0,"z1":0,"z2":20.00000000000000000000000000001}""")]
    [InlineData("""{"x1":-202.000000000000000000000000001,"z1":0,"z2":0}""")]
    [InlineData("""{"x1":0,"z1":-1e10,"z2":0}""")]
    public void RejectsIncompleteOrAmbiguousToolChange(string body)
    {
        using var json = JsonDocument.Parse(body);
        Assert.Equal(SwissToolChange.Invalid,
            Assert.Throws<McpException>(() => SwissToolChange.Parse(json.RootElement)).Message);
    }

    [Fact]
    public void AcceptsMissingY2WhenUnrequested() =>
        Plan("X1", "Y1", "Z1", "X2", "Z2").VerifyChains(Chains() with { Y2 = null });

    [Theory]
    [InlineData("scale")]
    [InlineData("inverted")]
    [InlineData("reversed")]
    [InlineData("tilted")]
    [InlineData("missing")]
    [InlineData("short")]
    [InlineData("nonfinite")]
    public void RejectsWrongZ2TravelEvenWithoutExpectedAxes(string mismatch)
    {
        var chains = Chains();
        var z2 = chains.SubSpindle[2];
        var joint = z2.Joint!;
        var changed = mismatch switch
        {
            "scale" => joint with { Scale = 2 },
            "inverted" => joint with { Inverted = true },
            "reversed" => joint with { DirectionInBaseAtHome = [0, 0, 1] },
            "tilted" => joint with { DirectionInBaseAtHome = [1e-6, 0, -1] },
            "missing" => joint with { DirectionInBaseAtHome = null! },
            "short" => joint with { DirectionInBaseAtHome = [0, 0] },
            "nonfinite" => joint with { DirectionInBaseAtHome = [double.NaN, 0, -1] },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };
        chains.SubSpindle[2] = z2 with { Joint = changed };
        var error = Assert.Throws<McpException>(() => Plan("Z2").VerifyChains(chains));
        Assert.Equal("SWISS_LINEAR_LIMITS_READBACK", error.Message);
        Plan("X2").VerifyChains(chains);
    }

    [Fact]
    public void DistinguishesX2FromIndependentY2()
    {
        var chains = Chains();
        var x2 = chains.SubSpindle[1];
        var y2 = chains.Y2![1];
        chains.SubSpindle[1] = x2 with { Joint = x2.Joint! with { DirectionInBaseAtHome = [1, 0, 0] } };
        chains.Y2[1] = y2 with { Joint = y2.Joint! with { DirectionInBaseAtHome = [0, 1, 0] } };
        Assert.Throws<McpException>(() => Plan("X2").VerifyChains(chains));
        Assert.Throws<McpException>(() => Plan("Y2").VerifyChains(chains));
    }

    [Fact]
    public void RejectsDuplicateRoleOrAddressOutsideTheRequestedBranch()
    {
        var chains = Chains();
        var foreign = chains.MainSpindle[1] with { Axis = "Y2" };
        Assert.Throws<McpException>(() => Plan("Y2").VerifyChains(
            chains with { MainSpindle = [chains.MainSpindle[0], foreign] }));
        Assert.Throws<McpException>(() => Plan("Z1").VerifyChains(
            chains with { MainSpindle = [.. chains.MainSpindle, chains.MainSpindle[1]] }));
    }

    [Fact]
    public void RequiresIndependentY2WhenRequested()
    {
        var chains = Chains();
        var y2 = chains.Y2!;
        Assert.Throws<McpException>(() => Plan("Y2").VerifyChains(chains with { Y2 = null }));
        Assert.Throws<McpException>(() => Plan("Y2").VerifyChains(
            chains with { Y2 = [y2[0], chains.SubSpindle[1], y2[1]] }));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("guid")]
    [InlineData("empty guid")]
    [InlineData("axis")]
    [InlineData("connection")]
    [InlineData("units")]
    [InlineData("min")]
    [InlineData("max")]
    [InlineData("parent")]
    [InlineData("limits enabled")]
    [InlineData("home")]
    [InlineData("design")]
    [InlineData("direction")]
    public void RequiresBothSharedBranchesToMatch(string mismatch)
    {
        var chains = Chains();
        var axial = chains.Axial11;
        var x1 = axial[2];
        var joint = x1.Joint!;
        SwissChainNode[] changed = mismatch switch
        {
            "missing" => [axial[0], axial[1], .. axial[3..]],
            "parent" => [axial[0], x1, axial[1], .. axial[3..]],
            "guid" => Replace(x1 with { Guid = Guid.NewGuid().ToString() }),
            "empty guid" => Replace(x1 with { Guid = Guid.Empty.ToString() }),
            "axis" => Replace(x1 with { Axis = "Y1" }),
            "connection" => Replace(x1 with { Connection = "Rotary" }),
            "units" => Replace(x1 with { Joint = joint with { Units = "deg" } }),
            "min" => Replace(x1 with { Joint = joint with { Min = joint.Min - 0.125 } }),
            "max" => Replace(x1 with { Joint = joint with { Max = joint.Max + 0.125 } }),
            "limits enabled" => Replace(x1 with { Joint = joint with { LimitsEnabled = false } }),
            "home" => Replace(x1 with { Joint = joint with { Home = 1 } }),
            "design" => Replace(x1 with { Joint = joint with { Design = 1 } }),
            "direction" => Replace(x1 with { Joint = joint with { DirectionInBaseAtHome = [-1, 0, 0] } }),
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };

        Assert.Throws<McpException>(() => Plan("X1").VerifyChains(chains with { Axial11 = changed }));

        SwissChainNode[] Replace(SwissChainNode replacement) => [axial[0], axial[1], replacement, .. axial[3..]];
    }

    private static SwissLinearLimits Plan(params string[] roles) =>
        SwissLinearLimits.Parse(JsonSerializer.SerializeToElement(roles.Select(role =>
        {
            var (min, max) = Bounds(role);
            return new { role, min, max };
        })));

    private static SwissChains Chains()
    {
        var root = Node("Base");
        var y1 = Linear("Y1", [0, 1, 0]);
        var x1 = Linear("X1", [1, 0, 0]);
        return new(
            [root, y1, x1, Node("ToolHolder", holderNumber: 7)],
            [root, y1, x1, Node("B", "Rotary", axis: "B"), Node("ToolHolder", holderNumber: 11)],
            [root, Linear("Z1", [0, 0, -1]), Node("C1", "Rotary", axis: "C1"), Node("MainSpindle")],
            [root, Linear("X2", [0, 1, 0]), Linear("Z2", [0, 0, -1]),
                Node("C2", "Rotary", axis: "C2"), Node("SubSpindle")],
            [root, Linear("Y2", [1, 0, 0])]);
    }

    private static SwissChainNode Linear(string role, double[] direction)
    {
        var (min, max) = Bounds(role);
        return Node(role, "Linear", role) with
        {
            Joint = new("mm", min, max, true, 0, 0, 1, false, "Continues", direction)
        };
    }

    private static (double Min, double Max) Bounds(string role)
    {
        int position = Array.IndexOf(AllRoles, role) + 1;
        return (-position * 10.125, position * 20.25);
    }

    private static SwissChainNode Node(string role, string connection = "Fixed", string? axis = null,
        int? holderNumber = null) => new(Guid.NewGuid().ToString(), role, axis, connection, holderNumber, null);
}
