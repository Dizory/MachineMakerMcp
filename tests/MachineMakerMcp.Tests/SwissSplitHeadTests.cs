using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissSplitHeadTests
{
    private const string ManifestPin = "ce821b43ce21520680463baff09890a0e4b134e2527adaad702fa48ce6f80237";
    private static readonly string[] HeadFiles = ["part-0001.osd", "part-0002.osd"];
    private static readonly string[] SpindleAxes = ["C1", "C2"];
    private static readonly string[] NodeRoles = ["Base", "X2", "Y1", "Y2", "Z1", "Z2"];
    private static readonly string[] PackageFiles =
        ["assembly.mm.json", .. HeadFiles, .. SpindleAxes.Concat(NodeRoles).Select(id => id + ".osd")];
    private static readonly string[] AcceptanceFields = ["generateCh", "toolChangeMm", "linearLimitsMm"];
    private static readonly Dictionary<string, string> ImagePins = new()
    {
        ["C1"] = "ccfdcab2839932d53b3c0e4e1212e6bdaa26aeb4c98a69c091c2fb729d188996",
        ["C2"] = "454bc477a388ad881782af3e96d90c0c040899876a78b51b3e1bf9610e9ae067",
        ["Base"] = "9891084b3f7a4fd015ac084c6a324970bab6869dcdb8d2e830628d6e8867fc31",
        ["X2"] = "95499eda28dda443a30083cce3142bf948514b2c6c251f1d6e863fd723e4430f",
        ["Y1"] = "41b99d7bac786e426c5d53283144083b88f90a75e9259c62ecea674f9c2dd8e2",
        ["Y2"] = "954d952dcbb829a16409773a57e3a99b06c1ab76face4993d6feecc4cceb574a",
        ["Z1"] = "683c9635b8fbf3be32b90490952901e336a226e7a894027c98ad4cda9417ac3f",
        ["Z2"] = "1031b298fe446c333d390e54df70e20917d9ae13784bd5c0323ad525be8ccb13"
    };

    private static async Task<(JsonElement Result, string Directory)> ReadNewOutput(Func<Task<string>> create)
    {
        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var existing = Directory.GetDirectories(temp, "MachineMakerSwissImages-*")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = JsonSerializer.Deserialize<JsonElement>(await create());
        string directory = ReadString(result, "directory");
        Assert.True(Path.IsPathFullyQualified(directory), directory);
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        Assert.Equal(temp, Path.GetDirectoryName(directory), StringComparer.OrdinalIgnoreCase);
        Assert.StartsWith("MachineMakerSwissImages-", Path.GetFileName(directory), StringComparison.Ordinal);
        Assert.False(existing.Contains(directory), directory);
        Assert.False(File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint), directory);

        return (result, directory);
    }

    [Theory]
    [InlineData(null, 45.25)]
    [InlineData("0", 0d)]
    [InlineData("37.5", 37.5)]
    [InlineData("90", 90d)]
    [InlineData("45250e-3", 45.25)]
    public async Task PreparesPinnedSplitHeadPackageAndArguments(string? initialDegJson, double expectedInitialDeg)
    {
        using var initialDeg = initialDegJson is null ? null : JsonDocument.Parse(initialDegJson);
        var (result, directory) = await ReadNewOutput(() =>
            OsdTools.PrepareSwissControlExample(splitHead: true, initialDeg: initialDeg?.RootElement));
        string manifest = Path.Combine(directory, "assembly.mm.json");
        try
        {
            Assert.Equal("mm.swiss-control-example/1", ReadString(result, "schema"));
            Assert.True(result.GetProperty("temporary").GetBoolean());
            Assert.NotEmpty(ReadString(result, "source"));
            Assert.Equal(ManifestPin, ReadString(result, "manifestSha256"));
            foreach (string flag in new[] { "machineCoreVerified", "camVerified", "editorVerified", "motionChecked", "chChecked" })
                Assert.False(result.GetProperty(flag).GetBoolean(), flag);
            Assert.Equal(PackageFiles.Order(StringComparer.Ordinal),
                Directory.GetFileSystemEntries(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));

            Assert.Equal(ManifestPin, HashFile(manifest));
            using var manifestDocument = JsonDocument.Parse(File.ReadAllBytes(manifest));
            var models = manifestDocument.RootElement.GetProperty("models").EnumerateArray().ToArray();
            Assert.Equal(HeadFiles, models.Select(model => ReadString(model, "path")));
            foreach (var model in models)
                Assert.Equal(ReadString(model, "sha256"), HashFile(Path.Combine(directory, ReadString(model, "path"))));

            const string anglesField = "swissHeadAnglesDeg";
            foreach (string field in new[] { "previewArguments", "imageArguments", "assemblyArguments" })
            {
                var args = result.GetProperty(field);
                Assert.Equal(manifest, ReadString(args, "path"), StringComparer.OrdinalIgnoreCase);
                Assert.Equal(ManifestPin, ReadString(args, "manifestSha256"));
                Assert.False(args.TryGetProperty("groupByBranch", out _), field);
                Assert.False(args.TryGetProperty("rebaseTranslations", out _), field);
                Assert.False(args.TryGetProperty(anglesField, out _), field);
                Assert.Equal(new[] { ("/Items/0", "fixed"), ("/Items/1", "rotating") },
                    args.GetProperty("bindings").EnumerateArray()
                        .Select(binding => (ReadString(binding, "nodeId"), ReadString(binding, "branch")))
                        .OrderBy(binding => binding.Item1, StringComparer.Ordinal));

                var setup = args.GetProperty("setup");
                Assert.Equal(expectedInitialDeg, setup.GetProperty("initialDeg").GetDouble());
                Assert.Equal(0d, setup.GetProperty("designDeg").GetDouble());
                Assert.Equal(10d, setup.GetProperty("thicknessMm").GetDouble());
                Assert.Equal(new[] { 12.5, -25.25, 37.75 }, ReadVector(setup, "centerInX1Mm"));
                var holders = setup.GetProperty("holderPositionsMm");
                Assert.Equal(new[] { 9.25, -40.25, 7.25 }, ReadVector(holders, "lathe7"));
                Assert.Equal(new[] { -32d, -5.25, -1.5 }, ReadVector(holders, "axial11"));

                var transform = args.GetProperty("assemblyToX1");
                Assert.Equal("X1", ReadString(transform, "frame"));
                Assert.Equal("mm", ReadString(transform, "units"));
                Assert.Equal(new[] { 1d, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 },
                    ReadVector(transform, "matrixRowMajor"));
            }

            var imageArguments = result.GetProperty("imageArguments");
            var headImageArguments = result.GetProperty("headImageArguments");
            Assert.Equal(imageArguments.EnumerateObject().Select(property => property.Name)
                    .Append(anglesField).Order(StringComparer.Ordinal),
                headImageArguments.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            foreach (var property in imageArguments.EnumerateObject())
                Assert.True(JsonElement.DeepEquals(property.Value, headImageArguments.GetProperty(property.Name)), property.Name);
            Assert.Equal(new[] { 0d, expectedInitialDeg, 90d }.Distinct(),
                ReadVector(headImageArguments, anglesField));

            var assembly = result.GetProperty("assemblyArguments");
            foreach (string field in AcceptanceFields)
                Assert.False(assembly.TryGetProperty(field, out _), field);
            var axes = assembly.GetProperty("expectedAxes").EnumerateArray().ToArray();
            Assert.Equal(new[] { "B", "C1", "C2", "X1", "X2", "Y1", "Y2", "Z1", "Z2" },
                axes.Select(axis => ReadString(axis, "axis")).Order(StringComparer.Ordinal));
            var head = Assert.Single(axes, axis => ReadString(axis, "axis") == "B");
            Assert.Equal("X1", ReadString(head, "parentRole"));
            Assert.Equal("Manual", ReadString(head, "control"));
            Assert.Equal(expectedInitialDeg, head.GetProperty("home").GetDouble());
            Assert.Equal(90d, head.GetProperty("max").GetDouble());

            using var referenceStream = typeof(OsdTools).Assembly.GetManifestResourceStream("swiss-control.assemble.json")!;
            var expectedAxes = JsonNode.Parse(referenceStream)!["expectedAxes"]!.AsArray();
            var expectedHead = Assert.Single(expectedAxes, axis => axis!["axis"]!.GetValue<string>() == "B")!;
            expectedHead["home"] = expectedInitialDeg;
            Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(expectedAxes),
                assembly.GetProperty("expectedAxes")));

            CheckImages(assembly.GetProperty("spindleImages"), "axis", "axis-local", SpindleAxes);
            CheckImages(assembly.GetProperty("nodeImages"), "role", "node-local", NodeRoles);
        }
        finally
        {
            RemoveOutput(directory, PackageFiles);
        }

        void CheckImages(JsonElement images, string idField, string frame, string[] ids)
        {
            Assert.Equal(ids, images.EnumerateArray().Select(image => ReadString(image, idField)).Order(StringComparer.Ordinal));
            foreach (var image in images.EnumerateArray())
            {
                string id = ReadString(image, idField);
                string path = Path.Combine(directory, id + ".osd");
                Assert.Equal(path, ReadString(image, "path"), StringComparer.OrdinalIgnoreCase);
                Assert.Equal("mm", ReadString(image, "units"));
                Assert.Equal(frame, ReadString(image, "frame"));
                Assert.Equal(ImagePins[id], ReadString(image, "sourceSha256"));
                Assert.Equal(ImagePins[id], HashFile(path));
            }
        }
    }

    [Fact]
    public async Task AcceptanceSetupAddsTravelAndToolChangeToAssemblyArgumentsOnly()
    {
        const double initialDeg = 37.5625;
        var (result, directory) = await ReadNewOutput(() => OsdTools.PrepareSwissControlExample(
            splitHead: true, initialDeg: JsonSerializer.SerializeToElement(initialDeg), acceptanceSetup: true));
        try
        {
            var assembly = result.GetProperty("assemblyArguments");
            Assert.True(assembly.GetProperty("generateCh").GetBoolean());
            Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(new { x1 = 0, z1 = -100, z2 = 0 }),
                assembly.GetProperty("toolChangeMm")));

            // Values and order from contracts/swiss/type-a-split-travel.json.
            (string Role, double Min, double Max)[] travel =
            [
                ("X1", -42.5, 75), ("Y1", -64, 32.5), ("Z1", -160, 5),
                ("X2", -25, 50.125), ("Y2", -15, 30.25), ("Z2", -120.5, 20)
            ];
            Assert.Equal(travel, assembly.GetProperty("linearLimitsMm").EnumerateArray().Select(ReadTravel));

            var axes = assembly.GetProperty("expectedAxes").EnumerateArray().ToDictionary(row => ReadString(row, "role"));
            foreach (var limit in travel)
                Assert.Equal(limit, ReadTravel(axes[limit.Role]));
            Assert.Equal(initialDeg, axes["B"].GetProperty("home").GetDouble());

            foreach (string field in new[] { "previewArguments", "imageArguments", "headImageArguments" })
            {
                var args = result.GetProperty(field);
                foreach (string acceptanceField in AcceptanceFields)
                    Assert.False(args.TryGetProperty(acceptanceField, out _), $"{field}.{acceptanceField}");
            }
        }
        finally { RemoveOutput(directory, PackageFiles); }

        static (string Role, double Min, double Max) ReadTravel(JsonElement row) =>
            (ReadString(row, "role"), row.GetProperty("min").GetDouble(), row.GetProperty("max").GetDouble());
    }

    [Fact]
    public async Task SplitAssemblyMatchesTenControlSlotsWithoutPassingGeometryToTheSkeleton()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (example, directory) = await ReadNewOutput(() => OsdTools.PrepareSwissControlExample(splitHead: true));
        try
        {
            var args = example.GetProperty("assemblyArguments");
            var setup = args.GetProperty("setup");
            var axes = args.GetProperty("expectedAxes");
            var spec = SwissAxisComparison.Parse(axes);
            var byRole = axes.EnumerateArray().ToDictionary(row => ReadString(row, "role"));
            Assert.Equal("Base", ReadString(byRole["Y2"], "parentRole"));
            Assert.Equal("Y1", ReadString(byRole["X1"], "parentRole"));
            Assert.Equal("X1", ReadString(byRole["B"], "parentRole"));

            var spindles = await OsdTools.ReadSpindleImages(args.GetProperty("spindleImages"), default);
            var nodes = await OsdTools.ReadSwissNodeImages(args.GetProperty("nodeImages"), default);
            // Reading the requested Y2 chain does not imply a write to its limits.
            var job = new SwissControlPair.SkeletonJob(setup, spindles.Length != 0,
                nodes.Select(image => image.Axis).ToArray(), spec.IncludesY2);
            Assert.True(job.ReadY2);
            var plan = SwissControlPair.Prepare(job, default);
            Assert.True(plan.ReadY2);
            Assert.Null(plan.LinearLimits);
            Assert.True(plan.IncludeSpindles);
            Assert.Equal(NodeRoles, plan.NodeRoles);
            Assert.Equal(new[] { ("fixed", "AxisX1"), ("rotating", "AxisB") },
                plan.Parts.Select(part => (part.Branch, part.ParentId)));
            Assert.Equal(45.25, plan.Initial);
            Assert.Equal(byRole["B"].GetProperty("home").GetDouble(), plan.Initial);
            Assert.Equal(0d, plan.Design);
            Assert.Equal([9.25, -40.25, 7.25], plan.Setup.Holders.Lathe7);
            Assert.Equal([-32d, -5.25, -1.5], plan.Setup.Holders.Axial11);

            var final = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var image in spindles.Concat(nodes))
            {
                string stem = image.Axis == "Base" ? "Base" : "Axis" + image.Axis;
                Assert.Equal(stem, SwissImageNodes.Stem(image.Axis));
                Assert.Equal(image.Axis == "Base" ? "Schema" : stem, image.ParentId);
                Assert.Equal(ImagePins[image.Axis], image.Sha256);
                Assert.Equal(image.Sha256, OsdTools.Hash(image.Bytes));
                final.Add(stem, image.Sha256);
            }
            var (head, output) = await ReadNewOutput(() => OsdTools.CreateSwissOsdImages(
                ReadString(args, "path"), ReadString(args, "manifestSha256"), setup,
                args.GetProperty("assemblyToX1"), args.GetProperty("bindings")));
            try
            {
                foreach (var image in head.GetProperty("images").EnumerateArray())
                {
                    string stem = ReadString(image, "parentId");
                    Assert.Contains(plan.Parts, part => part.ParentId == stem && part.Branch == ReadString(image, "branch"));
                    Assert.Equal(stem + ".osd", ReadString(image, "model"));
                    string hash = HashFile(Path.Combine(output, stem + ".osd"));
                    Assert.Equal(ReadString(image, "sha256"), hash);
                    final.Add(stem, hash);
                }
                Assert.Equal("4666d716d631f3ce11bfe82b12a51311ed957d13286e7c36fabf05e585335a95", final["AxisX1"]);
                Assert.Equal("00c89bbec620afd5a7412ddf79a2a606e0b1721e4599b670e3bceeb5c4a36c99", final["AxisB"]);
            }
            finally { RemoveOutput(output, ["AxisX1.osd", "AxisB.osd"]); }

            Assert.Equal(10, final.Count);
            Assert.Equal(byRole.Keys.Select(role => "Axis" + role).Append("Base").Order(StringComparer.Ordinal),
                final.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(final.Keys.Order(StringComparer.Ordinal), plan.Images.Keys.Order(StringComparer.Ordinal));
            Assert.Equal("f0bfa45f3e60d7e44fb7fe05251507ca8b73e8272b906a7b47ee5b62624708eb",
                OsdTools.Hash(plan.Images["AxisC1"]));
            var control = OsdExchange.Read(plan.Images["AxisC1"], default, out _);
            foreach (var bytes in plan.Images.Values)
            {
                var image = OsdExchange.Read(bytes, default, out _);
                Assert.Equal(control.payloadSha256, image.payloadSha256);
                Assert.DoesNotContain(image.sha256, final.Values);
            }
        }
        finally { RemoveOutput(directory, PackageFiles); }
    }

    private static void RemoveOutput(string directory, string[] files)
    {
        foreach (string name in files) File.Delete(Path.Combine(directory, name));
        Directory.Delete(directory);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("7")]
    public async Task SplitHeadRejectsExplicitMeasurements(string json)
    {
        using var document = JsonDocument.Parse(json);
        var error = await Assert.ThrowsAsync<McpException>(() =>
            OsdTools.PrepareSwissControlExample(measurements: document.RootElement, splitHead: true));
        Assert.Equal("SWISS_EXAMPLE_MODE_CONFLICT", error.Message);
    }

    [Theory]
    [InlineData("null", "SWISS_B_FORMAT")]
    [InlineData("\"37.5\"", "SWISS_B_FORMAT")]
    [InlineData("true", "SWISS_B_FORMAT")]
    [InlineData("{}", "SWISS_B_FORMAT")]
    [InlineData("[]", "SWISS_B_FORMAT")]
    [InlineData("-1", "SWISS_B_RANGE")]
    [InlineData("90.25", "SWISS_B_RANGE")]
    [InlineData("0.1", "SWISS_ANGLE_PRECISION")]
    public async Task SplitHeadRejectsInvalidInitialDeg(string json, string expectedError)
    {
        using var document = JsonDocument.Parse(json);
        var error = await Assert.ThrowsAsync<McpException>(() =>
            OsdTools.PrepareSwissControlExample(splitHead: true, initialDeg: document.RootElement));
        Assert.Equal(expectedError, error.Message);
    }

    [Theory]
    [InlineData("90.000000000000001", false)]
    [InlineData("90.000000000000001", true)]
    [InlineData("-1e-500", false)]
    [InlineData("-1e-500", true)]
    [InlineData("45.250000000000001", false)]
    [InlineData("45.250000000000001", true)]
    public async Task SplitHeadRejectsInitialDegRoundedByJsonConversion(string json, bool acceptanceSetup)
    {
        using var document = JsonDocument.Parse(json);
        var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.PrepareSwissControlExample(
            splitHead: true, initialDeg: document.RootElement, acceptanceSetup: acceptanceSetup));
        Assert.Equal("SWISS_ANGLE_PRECISION", error.Message);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "{}")]
    public async Task InitialDegRejectsConflictingModes(bool splitHead, string? measurementsJson)
    {
        using var initialDeg = JsonDocument.Parse("37.5");
        using var measurements = measurementsJson is null ? null : JsonDocument.Parse(measurementsJson);
        var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.PrepareSwissControlExample(
            measurements: measurements?.RootElement, splitHead: splitHead, initialDeg: initialDeg.RootElement));
        Assert.Equal("SWISS_EXAMPLE_MODE_CONFLICT", error.Message);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "{}")]
    [InlineData(true, "null")]
    public async Task AcceptanceSetupRejectsConflictingModes(bool splitHead, string? measurementsJson)
    {
        using var measurements = measurementsJson is null ? null : JsonDocument.Parse(measurementsJson);
        var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.PrepareSwissControlExample(
            measurements: measurements?.RootElement, splitHead: splitHead, acceptanceSetup: true));
        Assert.Equal("SWISS_EXAMPLE_MODE_CONFLICT", error.Message);
    }

    private static string ReadString(JsonElement element, string property) =>
        Assert.IsType<string>(element.GetProperty(property).GetString());

    private static IEnumerable<double> ReadVector(JsonElement element, string property) =>
        element.GetProperty(property).EnumerateArray().Select(value => value.GetDouble());

    private static string HashFile(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
}
