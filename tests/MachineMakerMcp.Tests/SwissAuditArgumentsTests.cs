using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissAuditArgumentsTests
{
    private const string XmlPath = "synthetic.xml";
    private static readonly string XmlDigest = new('f', 64);

    [Fact]
    public void PinsTenImagesInInputOrderAndSerializesCamelCase()
    {
        (string ParentId, string Status, string[] Path)[] rows =
        [
            ("AxisC2", "ok", ["Schema", "AxisX2", "AxisZ2", "AxisC2"]),
            ("AxisX1", "ok", ["Schema", "AxisY1", "AxisX1"]),
            ("Schema", "METADATA_ONLY", ["Schema"]),
            ("AxisB", "ok", ["Schema", "AxisY1", "AxisX1", "AxisB"]),
            ("AxisY1", "NO_SURFACE", ["Schema", "AxisY1"]),
            ("AxisZ1", "ok", ["Schema", "AxisZ1"]),
            ("AxisC1", "ok", ["Schema", "AxisZ1", "AxisC1"]),
            ("AxisY2", "EMPTY_AXIS", ["Schema", "AxisY2"]),
            ("AxisX2", "EMPTY_AXIS", ["Schema", "AxisX2"]),
            ("AxisZ2", "ok", ["Schema", "AxisX2", "AxisZ2"])
        ];
        var images = rows.Select((row, i) => (row.ParentId, Digest(i), row.Status)).ToArray();

        var arguments = SwissAuditArguments.Create(XmlPath, XmlDigest, Chains(), images);

        Assert.NotNull(arguments);
        var json = JsonSerializer.SerializeToElement(arguments, JsonSerializerOptions.Web);
        Assert.Equal(XmlPath, json.GetProperty("path").GetString());
        Assert.Equal(XmlDigest, json.GetProperty("sourceSha256").GetString());
        Assert.Equal(rows.Where(row => row.Status == "ok").Select(row => row.ParentId),
            json.GetProperty("requiredBodies").EnumerateArray().Select(value => value.GetString()));
        var pins = json.GetProperty("expectedImages");
        Assert.Equal(rows.Length, pins.GetArrayLength());
        for (int i = 0; i < rows.Length; i++)
        {
            Assert.Equal(rows[i].ParentId, pins[i].GetProperty("parentId").GetString());
            Assert.Equal(Digest(i), pins[i].GetProperty("sha256").GetString());
            Assert.Equal(rows[i].Path, pins[i].GetProperty("schemaPath").EnumerateArray().Select(value => value.GetString()));
            Assert.Equal(0, pins[i].GetProperty("schemaIndex").GetInt32());
        }
    }

    [Fact]
    public void AbsentOptionalY2KeepsItsHashWithoutASchemaLocation()
    {
        var arguments = SwissAuditArguments.Create(XmlPath, XmlDigest, Chains() with { Y2 = null },
            [("AxisY2", Digest(0), "EMPTY_AXIS"), ("AxisB", Digest(1), "ok")]);

        Assert.NotNull(arguments);
        Assert.Equal("AxisB", Assert.Single(arguments.RequiredBodies));
        Assert.Equal(new MachineImagePin("AxisY2", Digest(0)), arguments.ExpectedImages[0]);
    }

    [Fact]
    public void NoRequiredBodiesReturnsNull()
    {
        Assert.Null(SwissAuditArguments.Create(XmlPath, XmlDigest, Chains(),
            [("Schema", Digest(0), "METADATA_ONLY"), ("AxisY2", Digest(1), "EMPTY_AXIS"),
             ("AxisY1", Digest(2), "NO_SURFACE")]));
    }

    [Theory]
    [InlineData(27.5, true, new double[] { 0, 27.5, 90 })]
    [InlineData(0.0, false, new double[] { 0, 90 })]
    [InlineData(90.0, false, new double[] { 0, 90 })]
    public void ForHeadPreservesAuditInputsAndAddsDistinctAngles(double initial, bool includeExpectedAxes,
        double[] expectedAngles)
    {
        var arguments = SwissAuditArguments.Create(XmlPath, XmlDigest, Chains(),
            [("AxisB", Digest(0), "ok"), ("AxisZ1", Digest(1), "ok"), ("AxisX1", Digest(2), "ok")]);
        Assert.NotNull(arguments);
        var original = JsonSerializer.SerializeToElement(arguments, JsonSerializerOptions.Web);
        Assert.Equal(4, original.EnumerateObject().Count());
        using var axes = JsonDocument.Parse("""
            [{"role":"B","parentRole":"X1","axis":"B","connection":"Rotary","directionInBaseAtHome":[1,0,0],
              "units":"deg","min":0,"max":90,"home":27.5,"limitsEnabled":true,"control":"Manual"}]
            """);
        JsonElement? expectedAxes = includeExpectedAxes ? axes.RootElement : null;

        var result = arguments.ForHead(initial, expectedAxes);

        Assert.NotNull(result);
        var json = JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web);
        Assert.Equal(includeExpectedAxes ? 6 : 5, json.EnumerateObject().Count());
        foreach (var name in new[] { "path", "sourceSha256", "requiredBodies", "expectedImages" })
            Assert.True(JsonElement.DeepEquals(original.GetProperty(name), json.GetProperty(name)), name);
        Assert.Equal(expectedAngles, json.GetProperty("swissHeadAnglesDeg").EnumerateArray().Select(angle => angle.GetDouble()));
        Assert.Equal(includeExpectedAxes, json.TryGetProperty("expectedAxes", out var actualAxes));
        if (includeExpectedAxes)
            Assert.True(JsonElement.DeepEquals(axes.RootElement, actualAxes));
        Assert.True(JsonElement.DeepEquals(original, JsonSerializer.SerializeToElement(arguments, JsonSerializerOptions.Web)));
    }

    [Theory]
    [InlineData("AxisX1", "AxisB")]
    [InlineData("AxisB", "AxisX1")]
    public void ForHeadRequiresBothBodiesEvenWhenBothImagesArePinned(string missingBody, string presentBody)
    {
        var arguments = SwissAuditArguments.Create(XmlPath, XmlDigest, Chains(),
            [(missingBody, Digest(0), "NO_SURFACE"), (presentBody, Digest(1), "ok"), ("AxisZ1", Digest(2), "ok")]);

        Assert.NotNull(arguments);
        Assert.Contains(arguments.ExpectedImages, pin => pin.ParentId == missingBody);
        Assert.Null(arguments.ForHead(27.5, null));
    }

    [Fact]
    public void ConflictingPathsForOneAxisFailReadback()
    {
        var chains = Chains();
        var axialWithoutY1 = chains.Axial11.Where(node => node.Axis != "Y1").ToArray();

        AssertReadbackFailed(chains with { Axial11 = axialWithoutY1 }, ("AxisX1", Digest(0), "ok"));
    }

    [Fact]
    public void DuplicateImageParentFailsReadback()
    {
        AssertReadbackFailed(Chains(), ("AxisB", Digest(0), "ok"), ("AxisB", Digest(1), "EMPTY_AXIS"));
    }

    [Fact]
    public void MissingNonOptionalAxisPathFailsReadback()
    {
        var chains = Chains();
        AssertReadbackFailed(chains with { MainSpindle = [chains.MainSpindle[0]] },
            ("AxisB", Digest(0), "ok"), ("AxisC1", Digest(1), "EMPTY_AXIS"));
    }

    private static void AssertReadbackFailed(SwissChains chains,
        params (string ParentId, string Sha256, string Status)[] images)
    {
        var error = Assert.Throws<McpException>(() => SwissAuditArguments.Create(XmlPath, XmlDigest, chains, images));
        Assert.Equal("SWISS_AXIS_READBACK_FAILED", error.Message);
    }

    private static string Digest(int index) => index.ToString("x64");

    private static SwissChains Chains()
    {
        var root = Node("Base");
        var y1 = Node("Y1", "Y1");
        var x1 = Node("X1", "X1");
        return new(
            [root, y1, x1, Node("ToolHolder", holderNumber: 7)],
            [root, y1, x1, Node("B", "B"), Node("ToolHolder", holderNumber: 11)],
            [root, Node("Z1", "Z1"), Node("C1", "C1"), Node("MainSpindle")],
            [root, Node("X2", "X2"), Node("Z2", "Z2"), Node("C2", "C2"), Node("SubSpindle")],
            [root, Node("Y2", "Y2")]);
    }

    private static SwissChainNode Node(string role, string? axis = null, int? holderNumber = null) =>
        new(Guid.NewGuid().ToString(), role, axis, axis is null ? "Fixed" : "Linear", holderNumber, null);
}
