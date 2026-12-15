using System.Text.Json;

namespace MachineMakerMcp.Tests;

public class SwissLinearLimitJointTests
{
    private const string TwoRoles = """
        [{"role":"Z2","min":-120.5,"max":20},{"role":"Y2","min":-15,"max":30.25}]
        """;

    [Fact]
    public void EmptyPlanDoesNotResolveNodes()
    {
        var plan = SwissLinearLimits.Parse(null);

        Assert.False(plan.IncludesY2);
        plan.Apply(UnexpectedRole);
        plan.Verify(UnexpectedRole);
    }

    [Fact]
    public void ApplyWritesOnlyRequestedRangesAndPreservesZeroPositions()
    {
        using var input = JsonDocument.Parse(TwoRoles);
        var plan = SwissLinearLimits.Parse(input.RootElement);
        var nodes = new Dictionary<string, JointNode>
        {
            ["Z2"] = new("Z2", new Joint()),
            ["Y2"] = new("Y2", new Joint()),
            ["X2"] = new("X2", new Joint { Home = 7, DesignTimeValue = -4 })
        };
        var resolved = new HashSet<string>();

        Assert.True(plan.IncludesY2);
        plan.Apply(role =>
        {
            resolved.Add(role);
            return nodes[role];
        });

        Assert.Equal(new[] { "Y2", "Z2" }, resolved.Order());
        AssertJoint(nodes["Z2"].Connection!, -120.5f, 20, writes: 2);
        AssertJoint(nodes["Y2"].Connection!, -15, 30.25f, writes: 2);
        AssertJoint(nodes["X2"].Connection!, -200, 200, writes: 0, home: 7, design: -4);
    }

    [Theory]
    [InlineData("missing node")]
    [InlineData("missing connection")]
    [InlineData("fixed")]
    [InlineData("rotary")]
    [InlineData("wrong address")]
    [InlineData("shared joint")]
    [InlineData("nonzero home")]
    [InlineData("nonzero design")]
    [InlineData("disabled limits")]
    public void ApplyRejectsInvalidSecondJointBeforeWritingAnyRange(string fault)
    {
        using var input = JsonDocument.Parse(TwoRoles);
        var plan = SwissLinearLimits.Parse(input.RootElement);
        var firstJoint = new Joint();
        var secondJoint = new Joint
        {
            Home = fault == "nonzero home" ? 1 : 0,
            DesignTimeValue = fault == "nonzero design" ? -1 : 0,
            IsLimitsEnabled = fault != "disabled limits"
        };
        var firstNode = new JointNode("Z2", firstJoint);
        var secondNode = fault switch
        {
            "missing node" => null,
            "missing connection" => new JointNode("Y2", null),
            "fixed" => new JointNode("Y2", secondJoint, ConnectionKind.Fixed),
            "rotary" => new JointNode("Y2", secondJoint, ConnectionKind.Rotary),
            "wrong address" => new JointNode("Y1", secondJoint),
            "shared joint" => new JointNode("Y2", firstJoint),
            _ => new JointNode("Y2", secondJoint)
        };

        Assert.Throws<InvalidDataException>(() => plan.Apply(role => role switch
        {
            "Z2" => firstNode,
            "Y2" => secondNode,
            _ => UnexpectedRole(role)
        }));

        AssertJoint(firstJoint, -200, 200, writes: 0);
        Assert.Equal(0, secondJoint.RangeWrites);
        Assert.Equal(-200f, secondJoint.Min);
        Assert.Equal(200f, secondJoint.Max);
    }

    [Fact]
    public void ApplyRejectsASetterThatSilentlyClampsTheRequestedMaximum()
    {
        using var input = JsonDocument.Parse("""[{"role":"X1","min":-5,"max":25}]""");
        var plan = SwissLinearLimits.Parse(input.RootElement);
        var node = new JointNode("X1", new Joint { Ceiling = 20 });
        var error = Assert.Throws<InvalidDataException>(() => plan.Apply(_ => node));
        Assert.Equal("SWISS_LINEAR_LIMITS_READBACK", error.Message);
    }

    [Theory]
    [InlineData(-120.5f, 20f, true)]
    [InlineData(-120f, 20f, false)]
    [InlineData(-120.5f, 19.5f, false)]
    public void VerifyChecksBothBoundsOnAnIndependentJointWithoutWriting(float min, float max, bool matches)
    {
        using var input = JsonDocument.Parse("""[{"role":"Z2","min":-120.5,"max":20}]""");
        var plan = SwissLinearLimits.Parse(input.RootElement);
        var original = new JointNode("Z2", new Joint());
        plan.Apply(role => role == "Z2" ? original : UnexpectedRole(role));
        var reopenedJoint = new Joint(min, max);
        var reopened = new JointNode("Z2", reopenedJoint);

        void Verify() => plan.Verify(role => role == "Z2" ? reopened : UnexpectedRole(role));

        if (matches)
            Verify();
        else
            Assert.Throws<InvalidDataException>(Verify);

        AssertJoint(reopenedJoint, min, max, writes: 0);
    }

    private static object UnexpectedRole(string role) =>
        throw new InvalidOperationException($"Unexpected role {role}");

    private static void AssertJoint(Joint joint, float min, float max, int writes, float home = 0, float design = 0)
    {
        Assert.Equal(min, joint.Min);
        Assert.Equal(max, joint.Max);
        Assert.Equal(home, joint.Home);
        Assert.Equal(design, joint.DesignTimeValue);
        Assert.True(joint.IsLimitsEnabled);
        Assert.Equal(writes, joint.RangeWrites);
    }

    public enum ConnectionKind { Linear, Fixed, Rotary }

    public sealed record Axis(string Address);

    public sealed class JointNode(string address, Joint? connection, ConnectionKind kind = ConnectionKind.Linear)
    {
        public Axis AxisParameters { get; } = new(address);
        public Joint? Connection { get; } = connection;
        public ConnectionKind GetIncomingConnectionType() => kind;
        public Joint? GetIncomingMovableConnection() => Connection;
    }

    public sealed class Joint(float min = -200, float max = 200)
    {
        private float _min = min;
        private float _max = max;

        public int RangeWrites { get; private set; }
        public float Ceiling { get; init; } = float.PositiveInfinity;
        public float Min
        {
            get => _min;
            set
            {
                _min = value;
                RangeWrites++;
            }
        }

        public float Max
        {
            get => _max;
            set
            {
                _max = Math.Min(value, Ceiling);
                RangeWrites++;
            }
        }

        public float Home { get; set; }
        public float DesignTimeValue { get; set; }
        public bool IsLimitsEnabled { get; set; } = true;
    }
}
