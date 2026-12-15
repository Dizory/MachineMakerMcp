using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp.Tests;

public sealed class SwissAcceptancePairTests
{
    private const string XmlName = "MM_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.xml";
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "swiss-control-pair-tests");
    private static readonly string XmlPath = Path.Combine(Root, XmlName);
    private static readonly string[] Stems =
        ["Base", "AxisX1", "AxisB", "AxisC1", "AxisC2", "AxisX2", "AxisY1", "AxisY2", "AxisZ1", "AxisZ2"];

    [Fact]
    public void MatchesPinnedControlRequest()
    {
        Assert.True(SwissAcceptancePair.MatchesRequest(JsonSerializer.SerializeToElement(ControlRequest())));
    }

    [Theory]
    [InlineData("angle")]
    [InlineData("travel")]
    [InlineData("tool change")]
    [InlineData("missing Y2")]
    [InlineData("source hash")]
    [InlineData("CH disabled")]
    public void RejectsChangedControlRequest(string change)
    {
        var request = ControlRequest();
        var axes = ByRole(request, "expectedAxes");
        var limits = ByRole(request, "linearLimitsMm");
        var images = ByRole(request, "nodeImages");
        switch (change)
        {
            case "angle":
                request["setup"]!["initialDeg"] = 45.5;
                axes["B"]["home"] = 45.5;
                break;
            case "travel":
                foreach (var range in new[] { axes["X1"], limits["X1"] })
                {
                    range["min"] = -41.5;
                    range["max"] = 76;
                }
                break;
            case "tool change":
                request["toolChangeMm"]!["z1"] = -99;
                break;
            case "missing Y2":
                request["nodeImages"]!.AsArray().Remove(images["Y2"]);
                break;
            case "source hash":
                images["Base"]["sourceSha256"] = Digest("different source");
                break;
            case "CH disabled":
                request["generateCh"] = false;
                break;
        }

        var input = JsonSerializer.SerializeToElement(request);
        Assert.False(SwissAcceptancePair.MatchesRequest(input));
        var response = new JsonObject { ["axisComparison"] = new JsonObject { ["matches"] = false } };
        var original = response.DeepClone();
        SwissAcceptancePair.AddToResponse(response, XmlPath, Inventory(), input);
        Assert.True(JsonNode.DeepEquals(original, response));
    }

    [Theory]
    [InlineData("{}", "axis_comparison_missing")]
    [InlineData("""{"axisComparison":{}}""", "axis_comparison_missing")]
    [InlineData("""{"axisComparison":{"matches":"true"}}""", "axis_comparison_missing")]
    [InlineData("""{"axisComparison":{"matches":false}}""", "axis_mismatch")]
    [InlineData("""{"axisComparison":{"matches":true}}""", "image_set_mismatch")]
    public void ReportsWhyTheExactControlRequestHasNoPair(string json, string reason)
    {
        var response = JsonNode.Parse(json)!.AsObject();
        var expected = response.DeepClone().AsObject();
        expected["controlChPairUnavailable"] = reason;
        // The synthetic inventory never matches the acceptance pin. Axis errors take priority.
        SwissAcceptancePair.AddToResponse(response, XmlPath, Inventory(),
            JsonSerializer.SerializeToElement(ControlRequest()));
        Assert.False(response.ContainsKey("controlChPairArguments"));
        Assert.True(JsonNode.DeepEquals(expected, response));
    }

    [Fact]
    public void SerializesPinnedPosesAndInventoryHashes()
    {
        var inventory = Inventory();
        Array.Reverse(inventory.Files);
        var result = SwissAcceptancePair.FromInventory(XmlPath, inventory, ImageSetHash(inventory));
        Assert.NotNull(result);
        var json = JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web);

        Assert.Equal(XmlPath, json.GetProperty("path").GetString());
        Assert.Equal(Digest(XmlName), json.GetProperty("sourceSha256").GetString());
        Assert.Equal(0.001, json.GetProperty("toleranceMm").GetDouble());
        AssertBody(json.GetProperty("firstBody"), "AxisX1", Pose(-17.75, 10.8886606370768),
            Pose(-17.75, 10.8886606370768));
        AssertBody(json.GetProperty("secondBody"), "AxisY2", Pose(7), Pose(10));
    }

    [Theory]
    [InlineData("unrelated image hash")]
    [InlineData("missing Y2")]
    [InlineData("duplicate Y2")]
    [InlineData("missing XML")]
    public void RejectsUnverifiedInventory(string change)
    {
        var inventory = Inventory();
        var expectedHash = ImageSetHash(inventory);
        var files = inventory.Files.ToList();
        int y2 = files.FindIndex(entry => entry.Path == "Images/AxisY2.ch");
        int baseImage = files.FindIndex(entry => entry.Path == "Images/Base.osd");
        switch (change)
        {
            case "unrelated image hash":
                files[baseImage] = files[baseImage] with { Sha256 = Digest("different output") };
                break;
            case "missing Y2":
                files.RemoveAt(y2);
                break;
            case "duplicate Y2":
                files[baseImage] = files[y2];
                break;
            case "missing XML":
                files.RemoveAll(entry => entry.Path == XmlName);
                break;
        }

        Assert.Null(SwissAcceptancePair.FromInventory(XmlPath, inventory with { Files = files.ToArray() }, expectedHash));
    }

    private static JsonObject ControlRequest()
    {
        var original = ReadResource("assemble.json");
        var request = ReadResource("type-a-split-head.json");
        foreach (string key in new[] { "expectedAxes", "spindleImages", "nodeImages" })
            request[key] = original[key]!.DeepClone();

        request["path"] = Path.Combine(Root, "assembly.mm.json");
        foreach (string key in new[] { "spindleImages", "nodeImages" })
        {
            foreach (var image in request[key]!.AsArray())
                image!["path"] = Path.Combine(Root, Path.GetFileName(image["path"]!.GetValue<string>()));
        }

        request["linearLimitsMm"] = ReadResource("type-a-split-travel.json")["linearLimitsMm"]!.DeepClone();
        var axes = ByRole(request, "expectedAxes");
        foreach (var (role, range) in ByRole(request, "linearLimitsMm"))
        {
            axes[role]["min"] = range["min"]!.DeepClone();
            axes[role]["max"] = range["max"]!.DeepClone();
        }
        request["generateCh"] = true;
        request["toolChangeMm"] = new JsonObject { ["x1"] = 0, ["z1"] = -100, ["z2"] = 0 };
        return request;
    }

    private static JsonObject ReadResource(string name)
    {
        using var stream = typeof(OsdTools).Assembly.GetManifestResourceStream("swiss-control." + name)!;
        return JsonNode.Parse(stream)!.AsObject();
    }

    private static Dictionary<string, JsonNode> ByRole(JsonObject request, string key) =>
        request[key]!.AsArray().Select(row => row!).ToDictionary(row => row["role"]!.GetValue<string>());

    private static MillingInventory Inventory()
    {
        var paths = Stems.SelectMany(stem => new[] { $"Images/{stem}.osd", $"Images/{stem}.ch" }).Append(XmlName);
        return new(SwissOutput.Version, paths.Order(StringComparer.Ordinal)
            .Select(path => new MillingInventory.Entry(path, 123, Digest(path))).ToArray());
    }

    private static string ImageSetHash(MillingInventory inventory) =>
        Digest(string.Concat(inventory.Files.Where(entry => entry.Path.StartsWith("Images/", StringComparison.Ordinal))
            .Select(entry => (Name: Path.GetFileName(entry.Path), entry.Sha256))
            .OrderBy(entry => entry.Name, StringComparer.Ordinal)
            .Select(entry => $"{entry.Name} {entry.Sha256}\n")));

    private static string Digest(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(value)));

    private static double[] Pose(double x, double y = 0) => [1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, 0, 0, 0, 0, 1];

    private static void AssertBody(JsonElement body, string node, double[] separated, double[] overlap)
    {
        Assert.Equal(node, body.GetProperty("nodeId").GetString());
        Assert.Equal(Digest($"Images/{node}.osd"), body.GetProperty("osdSha256").GetString());
        Assert.Equal(Digest($"Images/{node}.ch"), body.GetProperty("chSha256").GetString());
        Assert.Equal(separated, body.GetProperty("separatedToBase").EnumerateArray().Select(value => value.GetDouble()));
        Assert.Equal(overlap, body.GetProperty("overlapToBase").EnumerateArray().Select(value => value.GetDouble()));
    }
}
