using System.Text.Json;
using ModelContextProtocol;
using Joint = MachineMakerMcp.Tests.SwissLinearLimitJointTests.Joint;
using JointNode = MachineMakerMcp.Tests.SwissLinearLimitJointTests.JointNode;

namespace MachineMakerMcp.Tests;

public sealed class SwissLinearLimitWorkerTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void OmittedLimitsAllowY2ReadbackFromComparisonOrImage(bool readY2, bool includeY2Image)
    {
        string[] roles = includeY2Image ? ["Y2"] : ["Y1"];
        var job = new SwissControlPair.SkeletonJob(Setup(), false, roles, readY2);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(job);
        using var wire = JsonDocument.Parse(payload);
        Assert.False(wire.RootElement.TryGetProperty(nameof(job.LinearLimitsMm), out _));

        var parent = SwissControlPair.Prepare(job, default);
        var worker = SwissWorker.PrepareSkeleton(payload);

        Assert.Equal(readY2 || includeY2Image, parent.ReadY2);
        Assert.Equal(parent.ReadY2, worker.ReadY2);
        Assert.Equal(includeY2Image, parent.Images.ContainsKey("AxisY2"));
        Assert.Equal(includeY2Image, worker.Images.ContainsKey("AxisY2"));
        Assert.Null(parent.LinearLimits);
        Assert.Null(worker.LinearLimits);
    }

    public enum Role { X1 }

    [Theory]
    [InlineData("AxisY2", "AxisX1")]
    [InlineData("AxisB", "AxisB")]
    [InlineData("AxisX1", "../AxisB")]
    public void RejectsUnassignedOrRepeatedHullStems(string first, string second)
    {
        var job = new SwissControlPair.SkeletonJob(Setup(), false, [], ChStems: [first, second]);
        var error = Assert.Throws<InvalidDataException>(() =>
            SwissWorker.PrepareSkeleton(JsonSerializer.SerializeToUtf8Bytes(job)));
        Assert.Equal("SWISS_CH_BINDING", error.Message);
    }

    [Fact]
    public void SerializesOnlyTheRequestedBodiesAndTheExplicitToolChange()
    {
        var position = JsonSerializer.SerializeToElement(new { x1 = 0, z1 = -100, z2 = 0 });
        var job = new SwissControlPair.SkeletonJob(Setup(), false, ["Y2"],
            ChStems: ["AxisX1", "AxisB"], ToolChangeMm: position);
        var plan = SwissWorker.PrepareSkeleton(JsonSerializer.SerializeToUtf8Bytes(job));
        Assert.Equal(job.ChStems, plan.ChStems);
        Assert.True(plan.ReadY2);
        Assert.Equal("X1(0) Z1(-100) Z2(0)", plan.ToolChange!.State);
    }

    public sealed class Mechanism(Joint joint)
    {
        public JointNode GetNodeByNodeType(Role role) => new(role.ToString(), joint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParentAndWorkerAgreeOnX1WithoutChangingTheRequestedY2Readback(bool readY2)
    {
        var limits = JsonSerializer.SerializeToElement(new[] { new { role = "X1", min = -42.5, max = 75 } });
        var job = new SwissControlPair.SkeletonJob(Setup(), false, [], readY2, limits);
        var parent = SwissControlPair.Prepare(job, default);
        var worker = SwissWorker.PrepareSkeleton(JsonSerializer.SerializeToUtf8Bytes(job));
        Assert.Equal(readY2, parent.ReadY2);
        Assert.Equal(readY2, worker.ReadY2);

        var source = new Joint();
        var target = SwissNative.LinearNodes(new Mechanism(source), typeof(Role));
        Assert.IsType<SwissLinearLimits>(worker.LinearLimits).Apply(target);
        Assert.Equal((-42.5f, 75f), (source.Min, source.Max));
        var copy = new Joint(source.Min, source.Max);
        var restored = SwissNative.LinearNodes(new Mechanism(copy), typeof(Role));
        Assert.IsType<SwissLinearLimits>(parent.LinearLimits).Verify(restored);
        Assert.Equal(0, copy.RangeWrites);
        copy.Max = 74;
        Assert.Throws<InvalidDataException>(() => worker.LinearLimits.Verify(restored));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Y2LimitsEnableReadbackWithOrWithoutAnImage(bool includeY2Image)
    {
        using var input = JsonDocument.Parse("""
            [{"role":"Y2","min":-15,"max":30.25},{"role":"Z2","min":-120.5,"max":20}]
            """);
        string[] roles = includeY2Image ? ["Base", "Y2"] : ["Base"];
        var job = new SwissControlPair.SkeletonJob(Setup(), true, roles, ReadY2: false,
            LinearLimitsMm: input.RootElement);

        var plan = SwissWorker.PrepareSkeleton(JsonSerializer.SerializeToUtf8Bytes(job));

        Assert.True(plan.ReadY2);
        Assert.True(plan.IncludeSpindles);
        Assert.Equal(roles, plan.NodeRoles);
        Assert.Equal(45.25, plan.Initial);
        Assert.Equal(12.5, plan.Design);
        Assert.Equal(new[] { 12.5, -25.25, 37.75 }, plan.Center);
        Assert.Equal(10d, plan.Thickness);
        Assert.Equal(includeY2Image, plan.Images.ContainsKey("AxisY2"));

        var limits = Assert.IsType<SwissLinearLimits>(plan.LinearLimits);
        var resolved = new List<string>();
        limits.Verify(role =>
        {
            resolved.Add(role);
            return role switch
            {
                "Y2" => new JointNode(role, new Joint(-15, 30.25f)),
                "Z2" => new JointNode(role, new Joint(-120.5f, 20)),
                _ => throw new InvalidOperationException(role)
            };
        });
        Assert.Equal(new[] { "Y2", "Z2" }, resolved.Order());
    }

    [Theory]
    [InlineData("""[{"role":"B","min":0,"max":20}]""", "SWISS_LINEAR_LIMITS_INVALID")]
    [InlineData("""[{"role":"Y2","min":-15,"max":30},{"role":"Y2","min":0,"max":31}]""", "SWISS_LINEAR_LIMITS_INVALID")]
    [InlineData("""[{"role":"Y2","min":-15,"max":0.1}]""", "SWISS_LINEAR_LIMITS_PRECISION")]
    public void RejectsInvalidLimitsWhilePreparingTheWorkerJob(string json, string expectedError)
    {
        using var input = JsonDocument.Parse(json);
        var job = new SwissControlPair.SkeletonJob(Setup(), false, [], LinearLimitsMm: input.RootElement);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(job);

        Assert.Equal(expectedError, Assert.Throws<McpException>(() => SwissControlPair.Prepare(job, default)).Message);
        Assert.Equal(expectedError, Assert.Throws<McpException>(() => SwissWorker.PrepareSkeleton(payload)).Message);
    }

    [Theory]
    [InlineData("\"Extra\":true")]
    [InlineData("\"LinearLimitsMm\":null")]
    [InlineData("\"ToolChangeMm\":null")]
    [InlineData("\"LinearLimitsMm\":[],\"LinearLimitsMm\":[]")]
    [InlineData("\"LinearLimitsMm\":[{\"role\":\"Y2\",\"min\":-15,\"max\":30,\"max\":31}]")]
    public void RejectsMalformedJobFields(string extra)
    {
        var job = new SwissControlPair.SkeletonJob(Setup(), false, []);
        string text = JsonSerializer.Serialize(job);
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(text[..^1] + "," + extra + "}");

        Assert.Throws<JsonException>(() => SwissWorker.PrepareSkeleton(payload));
    }

    private static JsonElement Setup() => JsonSerializer.SerializeToElement(new
    {
        initialDeg = 45.25,
        designDeg = 12.5,
        centerInX1Mm = new[] { 12.5, -25.25, 37.75 },
        thicknessMm = 10
    });
}
