using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissLinearLimitChainTests
{
    private static readonly string[] AllRoles = ["X1", "Y1", "Z1", "X2", "Y2", "Z2"];

    [Fact]
    public void AcceptsAllSixRolesWithIndependentY2() => Plan(AllRoles).VerifyChains(Chains());

    [Fact]
    public void AcceptsMissingY2WhenUnrequested() =>
        Plan("X1", "Y1", "Z1", "X2", "Z2").VerifyChains(Chains() with { Y2 = null });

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
