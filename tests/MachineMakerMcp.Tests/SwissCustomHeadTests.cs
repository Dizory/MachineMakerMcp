using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp.Tests;

public sealed class SwissCustomHeadTests
{
    private static readonly string[] SpindleAxes = ["C1", "C2"];
    private static readonly string[] NodeRoles = ["Base", "X2", "Y1", "Y2", "Z1", "Z2"];
    private static readonly string[] ModelFiles = SpindleAxes.Concat(NodeRoles).Select(id => id + ".osd").ToArray();
    private static readonly string[] AcceptanceFields = ["generateCh", "toolChangeMm", "linearLimitsMm"];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparesCustomHeadArgumentsAndOnlyTheEightTemplateModels(bool acceptanceSetup)
    {
        if (!OperatingSystem.IsWindows()) return;
        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        string inputDirectory = Path.Combine(temp, $"SwissCustomHeadInput-{Guid.NewGuid():N}");
        string manifest = Path.Combine(inputDirectory, "assembly.mm.json");
        var input = CustomHead(manifest);
        Assert.False(Directory.Exists(inputDirectory));

        var existing = Directory.GetDirectories(temp, "MachineMakerSwissImages-*")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = JsonSerializer.Deserialize<JsonElement>(await OsdTools.PrepareSwissControlExample(
            splitHead: true, acceptanceSetup: acceptanceSetup, customHead: input));
        string directory = ReadString(result, "directory");
        Assert.True(Path.IsPathFullyQualified(directory), directory);
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        Assert.Equal(temp, Path.GetDirectoryName(directory), StringComparer.OrdinalIgnoreCase);
        Assert.StartsWith("MachineMakerSwissImages-", Path.GetFileName(directory), StringComparison.Ordinal);
        Assert.False(existing.Contains(directory), directory);
        Assert.False(File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint), directory);

        try
        {
            Assert.Equal("mm.swiss-control-example/1", ReadString(result, "schema"));
            Assert.Equal("customHead", ReadString(result, "source"));
            Assert.False(result.GetProperty("headPackageVerified").GetBoolean());
            Assert.False(result.GetProperty("usesDefaultHolderPositions").GetBoolean());
            Assert.Equal(ReadString(input, "manifestSha256"), ReadString(result, "manifestSha256"));
            Assert.True(result.GetProperty("temporary").GetBoolean());
            foreach (string flag in new[] { "machineCoreVerified", "camVerified", "editorVerified", "motionChecked", "chChecked" })
                Assert.False(result.GetProperty(flag).GetBoolean(), flag);

            Assert.False(File.Exists(manifest));
            Assert.False(Directory.Exists(inputDirectory));
            Assert.Equal(ModelFiles.Order(StringComparer.Ordinal),
                Directory.GetFileSystemEntries(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));

            const string anglesField = "swissHeadAnglesDeg";
            foreach (string field in new[] { "previewArguments", "imageArguments", "headImageArguments", "assemblyArguments" })
            {
                var args = result.GetProperty(field);
                foreach (var property in input.EnumerateObject())
                    Assert.True(JsonElement.DeepEquals(property.Value, args.GetProperty(property.Name)), $"{field}.{property.Name}");
                Assert.False(args.TryGetProperty("groupByBranch", out _), field);
                Assert.False(args.TryGetProperty("rebaseTranslations", out _), field);
                if (field == "headImageArguments")
                    Assert.Equal(new[] { 0d, 30d, 90d }, args.GetProperty(anglesField).EnumerateArray().Select(angle => angle.GetDouble()));
                else
                    Assert.False(args.TryGetProperty(anglesField, out _), field);
                foreach (string acceptanceField in AcceptanceFields)
                    Assert.Equal(acceptanceSetup && field == "assemblyArguments", args.TryGetProperty(acceptanceField, out _));
            }

            var assembly = result.GetProperty("assemblyArguments");
            var axes = assembly.GetProperty("expectedAxes").EnumerateArray().ToDictionary(axis => ReadString(axis, "role"));
            Assert.Equal(30d, axes["B"].GetProperty("home").GetDouble());
            Assert.Equal("X1", ReadString(axes["B"], "parentRole"));
            Assert.Equal("Manual", ReadString(axes["B"], "control"));
            CheckImages(assembly.GetProperty("spindleImages"), "axis", "axis-local", SpindleAxes, directory);
            CheckImages(assembly.GetProperty("nodeImages"), "role", "node-local", NodeRoles, directory);
            if (acceptanceSetup)
            {
                Assert.True(assembly.GetProperty("generateCh").GetBoolean());
                Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(new { x1 = 0, z1 = -100, z2 = 0 }),
                    assembly.GetProperty("toolChangeMm")));
                (string Role, double Min, double Max)[] expectedTravel =
                [
                    ("X1", -42.5, 75), ("Y1", -64, 32.5), ("Z1", -160, 5),
                    ("X2", -25, 50.125), ("Y2", -15, 30.25), ("Z2", -120.5, 20)
                ];
                Assert.Equal(expectedTravel, assembly.GetProperty("linearLimitsMm").EnumerateArray().Select(ReadTravel));
                foreach (var limit in expectedTravel)
                    Assert.Equal(limit, ReadTravel(axes[limit.Role]));
            }
        }
        finally
        {
            foreach (string name in ModelFiles)
                File.Delete(Path.Combine(directory, name));
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
    }

    [Fact]
    public void CustomHeadIsOptionalInThePublishedToolSchema()
    {
        var tool = McpServerTool.Create(typeof(OsdTools).GetMethod(nameof(OsdTools.PrepareSwissControlExample))!);
        var schema = tool.ProtocolTool.InputSchema;
        Assert.True(schema.GetProperty("properties").TryGetProperty("customHead", out _));
        if (schema.TryGetProperty("required", out var required))
            Assert.DoesNotContain(required.EnumerateArray(), property => property.GetString() == "customHead");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task RejectsCustomHeadWithoutSplitModeOrWithSeparateInitialAngle(bool splitHead, bool specifyAngle)
    {
        string manifest = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"SwissCustomHeadInput-{Guid.NewGuid():N}", "assembly.mm.json"));
        var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.PrepareSwissControlExample(
            splitHead: splitHead, customHead: CustomHead(manifest),
            initialDeg: specifyAngle ? JsonSerializer.SerializeToElement(30) : null));
        Assert.Equal("SWISS_EXAMPLE_MODE_CONFLICT", error.Message);
    }

    [Theory]
    [InlineData("unknown", "SWISS_CUSTOM_HEAD_FORMAT")]
    [InlineData("missing", "SWISS_CUSTOM_HEAD_FORMAT")]
    [InlineData("null", "SWISS_CUSTOM_HEAD_FORMAT")]
    [InlineData("relative", "ASSEMBLY_PATH")]
    [InlineData("traversal", "ASSEMBLY_PATH")]
    [InlineData("digest", "LAYOUT_FORMAT")]
    [InlineData("same branch", "SWISS_OSD_PAIR_REQUIRED")]
    [InlineData("duplicate", "POSE_DUPLICATE")]
    [InlineData("foreign", "POSE_SOURCE")]
    [InlineData("missing binding", "POSE_INCOMPLETE")]
    [InlineData("frame", "POSE_FRAME")]
    [InlineData("units", "POSE_UNITS")]
    [InlineData("matrix", "POSE_MATRIX")]
    [InlineData("thickness", "SWISS_DIMENSION_PRECISION")]
    [InlineData("angle", "SWISS_ANGLE_PRECISION")]
    [InlineData("holder", "SWISS_HOLDER_PRECISION")]
    public async Task RejectsInvalidHeadBeforeCreatingOutput(string change, string code)
    {
        if (!OperatingSystem.IsWindows()) return;
        var head = JsonNode.Parse(CustomHead(@"C:\synthetic\assembly.mm.json").GetRawText())!.AsObject();
        switch (change)
        {
            case "unknown": head["expectedAxes"] = new JsonArray(); break;
            case "missing": head.Remove("setup"); break;
            case "null": head["bindings"] = null; head["path"] = null; break;
            case "relative": head["path"] = "assembly.mm.json"; break;
            case "traversal": head["path"] = @"C:\synthetic\..\assembly.mm.json"; break;
            case "digest": head["manifestSha256"] = new string('z', 64); break;
            case "same branch": head["bindings"]![0]!["branch"] = "rotating"; break;
            case "duplicate": head["bindings"]![0]!["nodeId"] = "/Items/0"; break;
            case "foreign": head["bindings"]![0]!["nodeId"] = "/Items/2"; break;
            case "missing binding": head["bindings"]!.AsArray().RemoveAt(0); break;
            case "frame": head["assemblyToX1"]!["frame"] = "Base"; break;
            case "units": head["assemblyToX1"]!["units"] = "inch"; break;
            case "matrix": head["assemblyToX1"]!["matrixRowMajor"]![0] = 2; break;
            case "thickness": head["setup"]!["thicknessMm"] = 0.0005; break;
            case "angle": head["setup"]!["initialDeg"] = 0.1; break;
            case "holder": head["setup"]!["holderPositionsMm"]!["lathe7"]![1] = -89.9990234375; break;
        }
        var error = await Assert.ThrowsAsync<McpException>(() =>
            OsdTools.PrepareSwissControlExample(splitHead: true, customHead: JsonSerializer.SerializeToElement(head)));
        Assert.Equal(code, error.Message);
    }

    [Fact]
    public void NonzeroDesignUsesBothSuppliedAnglesWithoutChangingTemplate()
    {
        if (!OperatingSystem.IsWindows()) return;
        var template = SwissControlPreset.Assembly();
        var original = template.DeepClone();
        var head = JsonNode.Parse(CustomHead(@"C:\synthetic\assembly.mm.json").GetRawText())!;
        head["setup"]!["designDeg"] = 12.5;
        var assembly = SwissTools.CustomHeadAssembly(JsonSerializer.SerializeToElement(head), template);
        var b = assembly["expectedAxes"]!.AsArray().Single(row => row!["role"]!.GetValue<string>() == "B")!;
        Assert.Equal(30.0, b["home"]!.GetValue<double>());
        Assert.Equal(12.5, b["design"]!.GetValue<double>());
        Assert.True(JsonNode.DeepEquals(original, template));
        Assert.False(SwissAcceptancePair.MatchesRequest(JsonSerializer.SerializeToElement(assembly)));
    }

    private static JsonElement CustomHead(string manifest) => JsonSerializer.SerializeToElement(new
    {
        path = manifest,
        manifestSha256 = new string('a', 64),
        setup = new
        {
            initialDeg = 30,
            designDeg = 0,
            centerInX1Mm = new[] { 20.5, -12.25, 40d },
            thicknessMm = 12.5,
            holderPositionsMm = new
            {
                lathe7 = new[] { 10d, -38.25, 9.5 },
                axial11 = new[] { -30d, -6.5, 2.25 }
            }
        },
        assemblyToX1 = new
        {
            frame = "X1",
            units = "mm",
            matrixRowMajor = new[] { 0d, -1, 0, 7.5, 1, 0, 0, -2, 0, 0, 1, 3.25, 0, 0, 0, 1 }
        },
        bindings = new[]
        {
            new { nodeId = "/Items/1", branch = "fixed" },
            new { nodeId = "/Items/0", branch = "rotating" }
        }
    });

    private static void CheckImages(JsonElement images, string idField, string frame, string[] ids, string directory)
    {
        var rows = images.EnumerateArray().ToArray();
        Assert.Equal(ids, rows.Select(row => ReadString(row, idField)).Order(StringComparer.Ordinal));
        foreach (var row in rows)
        {
            string path = Path.Combine(directory, ReadString(row, idField) + ".osd");
            Assert.Equal(path, ReadString(row, "path"), StringComparer.OrdinalIgnoreCase);
            Assert.Equal(frame, ReadString(row, "frame"));
            Assert.Equal("mm", ReadString(row, "units"));
        }
    }

    private static (string Role, double Min, double Max) ReadTravel(JsonElement row) =>
        (ReadString(row, "role"), row.GetProperty("min").GetDouble(), row.GetProperty("max").GetDouble());

    private static string ReadString(JsonElement element, string property) => element.GetProperty(property).GetString()!;
}
