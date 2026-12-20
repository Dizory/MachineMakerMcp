using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissOsdImageTests
{
    private const string Rotating = "/Items/0";
    private const string Fixed = "/Items/0/Items/0";
    private const string Extra = "/Items/1";
    private const int MeshMatrixOffset = 171;
    private const int MeshPayloadOffset = 299;
    private const int PointSnapSize = 49;
    private static readonly double[] SourcePose = [1,0,0,3, 0,1,0,-7, 0,0,1,11, 0,0,0,1];

    [Theory]
    [InlineData(0.1, 0.1, 0.1, 0.1, "SWISS_ANGLE_PRECISION")]
    [InlineData(45.25, 0, 0.0005, 0.1, "SWISS_DIMENSION_PRECISION")]
    [InlineData(45.25, 0, 0.1, 0.123456789, "SWISS_HOLDER_PRECISION")]
    [InlineData(45.25, 0.1, 0.0005, 0.123456789,
        "SWISS_ANGLE_PRECISION,SWISS_DIMENSION_PRECISION,SWISS_HOLDER_PRECISION")]
    [InlineData(45.25, 0, 0.1, 0.1, "")]
    public async Task ImagesReportXmlPrecisionWithoutChangingTheRequestedPose(
        double initial, double design, double centerX, double latheX, string errors)
    {
        using var package = new Package();
        var setup = JsonSerializer.SerializeToElement(new
        {
            initialDeg = initial, designDeg = design, centerInX1Mm = new[] { centerX, -2, 5 }, thicknessMm = 7,
            holderPositionsMm = new { lathe7 = new[] { latheX, 2, 3 }, axial11 = new[] { 4, 5, 6 } }
        });
        var (_, pose) = Inputs(0, 0, false);
        using var images = new Output(await OsdTools.CreateSwissOsdImages(package.ManifestPath, package.Pin,
            setup, pose, Bindings("fixed"), swissHeadAnglesDeg: [initial]));
        var head = images.Root.GetProperty("swissHeads")[0];
        Assert.Equal(initial - design, head.GetProperty("effectiveDeg").GetDouble());
        Assert.Equal(-latheX, head.GetProperty("holders").GetProperty("lathe7")[7].GetDouble());
        Assert.Equal(2, images.Root.GetProperty("images").GetArrayLength());
        Assert.Equal(errors.Length == 0, images.Root.TryGetProperty("headReference", out _));
        Assert.False(images.Root.GetProperty("machineCoreVerified").GetBoolean());
        if (errors.Length == 0)
        {
            Assert.False(images.Root.TryGetProperty("xmlPrecisionErrors", out _));
            return;
        }
        var expected = errors.Split(',');
        Assert.Equal(expected, images.Root.GetProperty("xmlPrecisionErrors").EnumerateArray()
            .Select(item => item.GetString()));
        var error = Assert.Throws<McpException>(() => SwissControlPair.Prepare(new(setup, false, []), default));
        Assert.Equal(expected[0], error.Message);
    }

    [Fact]
    public void SkeletonUsesOnlyThePinnedPairAndKeepsManualBSettings()
    {
        var setup = JsonSerializer.SerializeToElement(new
        {
            initialDeg = 45.25, designDeg = 12.5, centerInX1Mm = new[] { 12.5, -25.25, 37.75 }, thicknessMm = 10
        });
        var job = SwissControlPair.Create(setup, default);
        Assert.Equal(SwissOsdDraft.ManifestPin, Digest(job.Manifest));
        var plan = SwissOsdDraft.Prepare(job, default);
        Assert.Equal(32.75, plan.Setup.EffectiveDeg);
        Assert.Equal(["AxisX1", "AxisB"], plan.Parts.Select(p => p.ParentId));
        var head = SwissControlPair.Prepare(new(setup, false, []), default);
        Assert.False(head.IncludeSpindles);
        Assert.Equal(2, head.Images.Count);
        var full = SwissControlPair.Prepare(new(setup, true, []), default);
        Assert.True(full.IncludeSpindles);
        Assert.Equal(4, full.Images.Count);
        Assert.Equal(head.Images["AxisX1"], full.Images["AxisX1"]);
        Assert.Equal(head.Images["AxisB"], full.Images["AxisB"]);
        Assert.Equal(job.Images[0], full.Images["AxisC1"]);
        Assert.Equal(job.Images[1], full.Images["AxisC2"]);
        var all = SwissControlPair.Prepare(new(setup, true, ["Base", "Y1", "Y2", "X2", "Z1", "Z2"]), default);
        Assert.Equal(10, all.Images.Count);
        Assert.Equal(10, all.Images.Values.Select(Digest).Distinct().Count());
        var partial = SwissControlPair.Prepare(new(setup, false, ["Z2", "Base"]), default);
        Assert.Equal(["AxisB", "AxisX1", "AxisZ2", "Base"], partial.Images.Keys.Order(StringComparer.Ordinal));
        Assert.Throws<InvalidDataException>(() => SwissControlPair.Prepare(new(setup, false, ["../Base"]), default));
        job.Images[1][^1] ^= 1;
        var error = Assert.Throws<McpException>(() => SwissOsdDraft.Prepare(job, default));
        Assert.Equal("SWISS_DRAFT_PROFILE", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WritesBranchLocalImagesInManifestOrderRegardlessOfAngle(bool metadataOnly)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package(metadataOnly: metadataOnly);
        using var neutral = await Create(package, Bindings("fixed"), 45, 45);
        using var positive = await Create(package, Bindings("fixed"), 90, 0, checkSeparation: true);
        using var negative = await Create(package, Bindings("fixed"), 0, 90, checkSeparation: true);

        Assert.False(neutral.Root.TryGetProperty("swissHead", out _));
        var reversed = negative.Root.GetProperty("swissHead");
        Assert.Equal(0d, reversed.GetProperty("angleDeg").GetDouble());
        Assert.Equal(-90d, reversed.GetProperty("effectiveDeg").GetDouble());
        AssertBounds(reversed.GetProperty("rotatingBoundsMm"), [16, 34, -21], [17, 34, -20]);
        var head = positive.Root.GetProperty("swissHead");
        Assert.Equal("X1", head.GetProperty("frame").GetString());
        Assert.Equal("mm", head.GetProperty("units").GetString());
        Assert.Equal(90d, head.GetProperty("angleDeg").GetDouble());
        Assert.Equal(90d, head.GetProperty("effectiveDeg").GetDouble());
        // +90° about X through (8, -2, 5) maps (x, y, z) to (x, 3 - z, 7 + y).
        AssertBounds(head.GetProperty("rotatingBoundsMm"), [16, -38, 30], [17, -38, 31]);
        var separation = head.GetProperty("surfaceSeparation");
        if (metadataOnly)
        {
            Assert.Equal(JsonValueKind.Null, head.GetProperty("fixedBoundsMm").ValueKind);
            Assert.Equal(JsonValueKind.Null, separation.ValueKind);
        }
        else
        {
            AssertBounds(head.GetProperty("fixedBoundsMm"), [16, 23, 41], [17, 24, 41]);
            Assert.Equal("separated", separation.GetProperty("status").GetString());
            Assert.Equal(61d, separation.GetProperty("gapMm").GetDouble());
            Assert.Equal([0d, -1d, 0d], ReadVector(separation.GetProperty("normalInX1")));
        }

        foreach (var output in new[] { neutral, positive, negative })
        {
            double[] rotating = [0,0,-1,-36, 1,0,0,25, 0,-1,0,9, 0,0,0,1];
            double[] fixedPose = [0,-1,0,17, 1,0,0,23, 0,0,1,41, 0,0,0,1];
            Assert.Equal("mm.swiss-osd-images/1", output.Root.GetProperty("schema").GetString());
            Assert.Collection(output.Root.GetProperty("images").EnumerateArray(),
                image => AssertImage(output, image, package.Triangle, Rotating, "rotating",
                    "AxisB", rotating, "ok", 1),
                image => AssertImage(output, image, metadataOnly ? package.Metadata : package.Triangle,
                    Fixed, "fixed", "AxisX1", fixedPose, metadataOnly ? "METADATA_ONLY" : "ok",
                    metadataOnly ? 0 : 1));
        }

        foreach (string model in new[] { "AxisB.osd", "AxisX1.osd" })
        {
            byte[] baseline = File.ReadAllBytes(Path.Combine(neutral.Directory, model));
            Assert.Equal(baseline, File.ReadAllBytes(Path.Combine(positive.Directory, model)));
            Assert.Equal(baseline, File.ReadAllBytes(Path.Combine(negative.Directory, model)));
        }
    }

    [Fact]
    public async Task ReportsRequestedSwissHeadAnglesWithOneUnchangedImageSet()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package();
        var bindings = Bindings("fixed");
        const int design = 30;
        double[] angles = [90, 0, 60, 30];
        using var baseline = await Create(package, bindings, 45, design);
        using var output = await Create(package, bindings, 45, design, swissHeadAnglesDeg: angles);

        Assert.False(baseline.Root.TryGetProperty("headReference", out _));
        var reference = output.Root.GetProperty("headReference");
        Assert.Equal(design, reference.GetProperty("setup").GetProperty("designDeg").GetInt32());
        foreach (var name in new[] { "AxisX1", "AxisB" })
            Assert.Equal(Digest(File.ReadAllBytes(Path.Combine(output.Directory, name + ".osd"))),
                reference.GetProperty("axis" + name[4..] + "Sha256").GetString());
        Assert.False(output.Root.TryGetProperty("swissHead", out _));
        var heads = output.Root.GetProperty("swissHeads");
        Assert.Equal(angles, heads.EnumerateArray().Select(head => head.GetProperty("angleDeg").GetDouble()));
        Assert.True(JsonElement.DeepEquals(baseline.Root.GetProperty("images"), output.Root.GetProperty("images")));
        Assert.Equal(["AxisB.osd", "AxisX1.osd"], Directory.GetFiles(output.Directory)
            .Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach (var image in baseline.Root.GetProperty("images").EnumerateArray())
        {
            string model = image.GetProperty("model").GetString()!;
            Assert.Equal(image.GetProperty("sha256").GetString(),
                Digest(File.ReadAllBytes(Path.Combine(output.Directory, model))));
        }

        for (int i = 0; i < angles.Length; i++)
        {
            using var single = await Create(package, bindings, (int)angles[i], design, checkSeparation: true);
            Assert.Equal(angles[i] - design, heads[i].GetProperty("effectiveDeg").GetDouble());
            Assert.False(heads[i].TryGetProperty("holders", out _));
            Assert.True(JsonElement.DeepEquals(single.Root.GetProperty("swissHead"), heads[i]),
                $"Swiss head angle {angles[i]}°");
        }
    }

    private static readonly SwissTools.HolderPositions Positions = new([2, -3, 4], [-5, 6, 7]);

    [Fact]
    public async Task ReportsExplicitHolderFramesAtInitialAndRequestedAngles()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package();
        var bindings = Bindings("fixed");
        using var output = await Create(package, bindings, 90, 90,
            swissHeadAnglesDeg: [90, 0], positions: Positions);
        using var single = await Create(package, bindings, 90, 90, checkSeparation: true, positions: Positions);

        Assert.False(single.Root.GetProperty("swissHead").TryGetProperty("holders", out _));
        Assert.Collection(output.Root.GetProperty("swissHeads").EnumerateArray(),
            initial => AssertHolderFrames(initial, 90, 0, [0,-1,0,2, -1,0,0,3, 0,0,-1,-2, 0,0,0,1]),
            requested => AssertHolderFrames(requested, 0, -90, [0,-1,0,2, 0,0,-1,-9, 1,0,0,0, 0,0,0,1]));
    }

    [Fact]
    public async Task OverflowAtAnotherAngleKeepsBoundsWithoutInventingHolderPositions()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package();
        using var output = await Create(package, Bindings("fixed"), swissHeadAnglesDeg: [0, 45],
            positions: new([2, -3, 4], [-1.7e308, 6, 1.7e308]));
        var heads = output.Root.GetProperty("swissHeads");
        Assert.Equal(JsonValueKind.Object, heads[0].GetProperty("holders").ValueKind);
        Assert.Equal(JsonValueKind.Null, heads[1].GetProperty("holders").ValueKind);
        Assert.Equal(JsonValueKind.Array, heads[1].GetProperty("rotatingBoundsMm").ValueKind);
    }

    [Fact]
    public async Task UsesHolderSnapsWithoutReportingExplicitHolderFrames()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package();
        var bindings = Bindings("fixed");
        var snaps = HolderSnaps(Fixed, 0, Rotating, 0);
        using var output = await Create(package, bindings, holderSnaps: snaps, swissHeadAnglesDeg: [0, 90]);

        Assert.Equal(JsonValueKind.Object, output.Root.GetProperty("holderSelection").ValueKind);
        Assert.All(output.Root.GetProperty("swissHeads").EnumerateArray(),
            head => Assert.False(head.TryGetProperty("holders", out _)));
        var error = await Assert.ThrowsAsync<McpException>(async () =>
        {
            using var conflicting = await Create(package, bindings, holderSnaps: snaps,
                swissHeadAnglesDeg: [0, 90], positions: Positions);
        });
        Assert.Equal("SWISS_HOLDER_SNAP_CONFLICT", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportsNullSwissHeadBoundsAndSeparationForAnEmptyAxis(bool emptyRotating)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = emptyRotating ? GroupingPackage(emptySingleton: true) : new Package(metadataOnly: true);
        using var output = await Create(package, Bindings("fixed", emptyRotating ? 3 : 2), 45, 30,
            groupByBranch: emptyRotating, swissHeadAnglesDeg: [90]);

        Assert.False(output.Root.TryGetProperty("swissHead", out _));
        var head = Assert.Single(output.Root.GetProperty("swissHeads").EnumerateArray());
        Assert.Equal(90d, head.GetProperty("angleDeg").GetDouble());
        Assert.Equal(JsonValueKind.Null,
            head.GetProperty(emptyRotating ? "rotatingBoundsMm" : "fixedBoundsMm").ValueKind);
        Assert.Equal(JsonValueKind.Array,
            head.GetProperty(emptyRotating ? "fixedBoundsMm" : "rotatingBoundsMm").ValueKind);
        Assert.Equal(JsonValueKind.Null, head.GetProperty("surfaceSeparation").ValueKind);
    }

    [Fact]
    public async Task OverlappingSurfaceProjectionsAreInconclusive()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package();
        using var output = await Create(package, Bindings("fixed"), 45, 45, checkSeparation: true);

        var head = output.Root.GetProperty("swissHead");
        Assert.Equal(45d, head.GetProperty("angleDeg").GetDouble());
        Assert.Equal(0d, head.GetProperty("effectiveDeg").GetDouble());
        var separation = head.GetProperty("surfaceSeparation");
        Assert.Equal("inconclusive", separation.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, separation.GetProperty("gapMm").ValueKind);
        Assert.Equal(JsonValueKind.Null, separation.GetProperty("normalInX1").ValueKind);
    }

    [Theory]
    [InlineData(0, "fixed")]
    [InlineData(1, "fixed")]
    [InlineData(3, "fixed")]
    [InlineData(2, "rotating")]
    public async Task RejectsPackagesWithoutOneOccurrencePerBranch(int count, string secondBranch)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package(count);
        var exception = await Assert.ThrowsAsync<McpException>(async () =>
        {
            using var output = await Create(package, Bindings(secondBranch, count));
        });
        Assert.Equal("SWISS_OSD_PAIR_REQUIRED", exception.Message);
    }

    [Fact]
    public async Task RejectsModelBytesThatDoNotMatchManifestDigest()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package();
        File.WriteAllBytes(package.ModelPath, package.Metadata);
        var exception = await Assert.ThrowsAsync<McpException>(async () =>
        {
            using var output = await Create(package, Bindings("fixed"));
        });
        Assert.Equal("OSD_DIGEST_MISMATCH", exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GroupsMeshPayloadsInManifestOrderAndPreservesSingleton(bool emptySingleton)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = GroupingPackage(emptySingleton: emptySingleton);
        using var output = await Create(package, Bindings("fixed", 3), 90, 0,
            groupByBranch: true, checkSeparation: true);

        var head = output.Root.GetProperty("swissHead");
        AssertBounds(head.GetProperty("fixedBoundsMm"), [9, 19, 38], [18, 29, 46]);
        Assert.Equal(emptySingleton ? JsonValueKind.Null : JsonValueKind.Object,
            head.GetProperty("surfaceSeparation").ValueKind);
        JsonElement[] images = output.Root.GetProperty("images").EnumerateArray().ToArray();
        Assert.Equal("mm.swiss-osd-images/2", output.Root.GetProperty("schema").GetString());
        Assert.Equal(2, images.Length);
        Assert.All(images.SelectMany(image => image.GetProperty("sources").EnumerateArray()),
            source => Assert.False(source.TryGetProperty("translationToGroupMm", out _)));
        JsonElement rotating = Assert.Single(images, image => image.GetProperty("branch").GetString() == "rotating");
        JsonElement fixedImage = Assert.Single(images, image => image.GetProperty("branch").GetString() == "fixed");
        double[] rotatingPose = [0,0,-1,-36, 1,0,0,25, 0,-1,0,9, 0,0,0,1];
        double[] fixedPose = [0,-1,0,17, 1,0,0,23, 0,0,1,41, 0,0,0,1];
        byte[] singleton = File.ReadAllBytes(package.ModelPath);
        string singletonStatus = emptySingleton ? "METADATA_ONLY" : "ok";
        int singletonSnapCount = emptySingleton ? 0 : 1;
        Assert.Collection(rotating.GetProperty("sources").EnumerateArray(),
            source => AssertSource(source, Rotating, "shared.osd", singleton, singletonStatus, singletonSnapCount));
        AssertGroupedImage(output, rotating, "AxisB", singletonStatus, rotatingPose, singletonSnapCount,
            emptySingleton ? null : Digest(singleton[^PointSnapSize..]));
        byte[] singletonImage = File.ReadAllBytes(Path.Combine(output.Directory, "AxisB.osd"));
        Assert.Equal(singleton[..106], singletonImage[..106]);
        Assert.Equal(singleton[234..], singletonImage[234..]);
        for (int row = 0; row < 4; row++)
            for (int column = 0; column < 4; column++)
                Assert.Equal(rotatingPose[4 * row + column], BinaryPrimitives.ReadDoubleLittleEndian(
                    singletonImage.AsSpan(106 + (4 * column + row) * sizeof(double))));

        byte[] first = package.ReadModel("first.osd");
        byte[] second = package.ReadModel("second.osd");
        Assert.Collection(fixedImage.GetProperty("sources").EnumerateArray(),
            source => AssertSource(source, Fixed, "first.osd", first, "ok", 1),
            source => AssertSource(source, Extra, "second.osd", second, "ok", 1));
        byte[] snapRecords = [.. first[^PointSnapSize..], .. second[^PointSnapSize..]];
        AssertGroupedImage(output, fixedImage, "AxisX1", "ok", fixedPose, 2, Digest(snapRecords));

        byte[] expectedFixed = ExpectedPair(first, second);
        double[] union = [-4, -1, -3, 6, 8, 5];
        for (int i = 0; i < union.Length; i++)
            BinaryPrimitives.WriteDoubleLittleEndian(expectedFixed.AsSpan(106 + i * sizeof(double)), union[i]);
        WriteMatrix(expectedFixed, MeshMatrixOffset, fixedPose);
        Assert.Equal(expectedFixed, File.ReadAllBytes(Path.Combine(output.Directory, "AxisX1.osd")));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task MapsHolderSnapsWithoutChangingImageDigests(
        bool groupByBranch, bool rebaseTranslations, bool rebaseOrientations)
    {
        if (!OperatingSystem.IsWindows()) return;
        byte[] member = GroupMember(SourcePose);
        byte[] line = new byte[1 + 9 * sizeof(double)];
        line[0] = 9;
        BinaryPrimitives.WriteDoubleLittleEndian(line.AsSpan(1 + 3 * sizeof(double)), 1);
        BinaryPrimitives.WriteDoubleLittleEndian(line.AsSpan(1 + 8 * sizeof(double)), 1);
        int count = groupByBranch ? 3 : 2;
        using var package = new Package(count: count,
            sharedModel: [.. member[..^PointSnapSize], .. line, .. member[^PointSnapSize..]]);
        JsonElement bindings = Bindings("fixed", count);
        var holderSnaps = HolderSnaps(groupByBranch ? Extra : Fixed, 1, Rotating, 1);
        var (setup, assemblyToX1) = Inputs(90, 0, false);
        using var baseline = new Output(await OsdTools.CreateSwissOsdImages(package.ManifestPath, package.Pin,
            setup, assemblyToX1, bindings, groupByBranch: groupByBranch, rebaseTranslations: rebaseTranslations,
            rebaseOrientations: rebaseOrientations));
        using var output = new Output(await OsdTools.CreateSwissOsdImages(package.ManifestPath, package.Pin,
            setup, assemblyToX1, bindings, groupByBranch: groupByBranch, rebaseTranslations: rebaseTranslations,
            rebaseOrientations: rebaseOrientations, holderSnaps: holderSnaps, checkSeparation: true));
        using var preview = JsonDocument.Parse(await OsdTools.PreviewSwissOsdPackage(package.ManifestPath,
            package.Pin, setup, assemblyToX1, bindings, holderSnaps: holderSnaps));

        Assert.False(preview.RootElement.TryGetProperty("xmlPrecisionErrors", out _));
        Assert.False(output.Root.TryGetProperty("xmlPrecisionErrors", out _));
        Assert.False(baseline.Root.TryGetProperty("holderSelection", out _));
        Assert.False(baseline.Root.TryGetProperty("assemblyArguments", out _));
        Assert.False(baseline.Root.TryGetProperty("auditInputs", out _));
        Assert.False(baseline.Root.TryGetProperty("swissHead", out _));
        Assert.Equal("separated", output.Root.GetProperty("swissHead").GetProperty("surfaceSeparation")
            .GetProperty("status").GetString());
        foreach (string model in new[] { "AxisX1.osd", "AxisB.osd" })
            Assert.Equal(Digest(File.ReadAllBytes(Path.Combine(baseline.Directory, model))),
                Digest(File.ReadAllBytes(Path.Combine(output.Directory, model))));
        JsonElement selection = output.Root.GetProperty("holderSelection");
        JsonElement previewSelection = preview.RootElement.GetProperty("holderSelection");
        foreach (string field in new[] { "holderSnaps", "points", "localization" })
            Assert.True(JsonElement.DeepEquals(previewSelection.GetProperty(field), selection.GetProperty(field)), field);

        var expectedImageSnaps = JsonSerializer.SerializeToElement(new
        {
            lathe7 = new { parentId = "AxisX1", index = groupByBranch ? 3 : 1 },
            axial11 = new { parentId = "AxisB", index = 1 }
        });
        Assert.True(JsonElement.DeepEquals(expectedImageSnaps, selection.GetProperty("imageSnaps")));
        JsonElement selectedSetup = selection.GetProperty("setup");
        foreach (JsonProperty property in setup.EnumerateObject())
            Assert.True(JsonElement.DeepEquals(property.Value, selectedSetup.GetProperty(property.Name)), property.Name);
        Assert.True(JsonElement.DeepEquals(
            previewSelection.GetProperty("localization").GetProperty("xmlCandidate").GetProperty("holderPositionsMm"),
            selectedSetup.GetProperty("holderPositionsMm")));
        var expectedAssemblyArguments = JsonSerializer.SerializeToElement(new
        {
            path = package.ManifestPath,
            manifestSha256 = package.Pin,
            assemblyToX1,
            bindings,
            groupByBranch,
            rebaseTranslations,
            rebaseOrientations,
            setup = selectedSetup
        });
        Assert.True(JsonElement.DeepEquals(expectedAssemblyArguments, selection.GetProperty("assemblyArguments")));
        AssertHolderAuditInputs(output.Root, selection);
    }

    [Theory]
    [InlineData(0.1, 8, "SWISS_ANGLE_PRECISION")]
    [InlineData(0, 0.0005, "SWISS_DIMENSION_PRECISION")]
    public async Task HolderSnapsKeepPreviewDataButOmitAssemblyArgumentsOnXmlPrecisionLoss(
        double designDeg, double centerX, string expectedError)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package(sharedModel: GroupMember(SourcePose));
        var setup = JsonSerializer.SerializeToElement(new
        {
            initialDeg = 90, designDeg, centerInX1Mm = new[] { centerX, -2, 5 }, thicknessMm = 7
        });
        var (_, assemblyToX1) = Inputs(90, 0, false);
        var bindings = Bindings("fixed");
        var holderSnaps = HolderSnaps(Fixed, 0, Rotating, 0);
        using var preview = JsonDocument.Parse(await OsdTools.PreviewSwissOsdPackage(package.ManifestPath,
            package.Pin, setup, assemblyToX1, bindings, holderSnaps: holderSnaps));
        using var output = new Output(await OsdTools.CreateSwissOsdImages(package.ManifestPath, package.Pin,
            setup, assemblyToX1, bindings, holderSnaps: holderSnaps));

        var errors = preview.RootElement.GetProperty("xmlPrecisionErrors");
        Assert.Equal(expectedError, Assert.Single(errors.EnumerateArray()).GetString());
        Assert.True(JsonElement.DeepEquals(errors, output.Root.GetProperty("xmlPrecisionErrors")));

        var previewSelection = preview.RootElement.GetProperty("holderSelection");
        var selection = output.Root.GetProperty("holderSelection");
        var candidate = selection.GetProperty("localization").GetProperty("xmlCandidate");
        Assert.Equal(JsonValueKind.Object, candidate.ValueKind);
        Assert.True(JsonElement.DeepEquals(
            previewSelection.GetProperty("localization").GetProperty("xmlCandidate"), candidate));
        var selectedSetup = selection.GetProperty("setup");
        foreach (var property in setup.EnumerateObject())
            Assert.True(JsonElement.DeepEquals(property.Value, selectedSetup.GetProperty(property.Name)), property.Name);
        Assert.True(JsonElement.DeepEquals(candidate.GetProperty("holderPositionsMm"),
            selectedSetup.GetProperty("holderPositionsMm")));
        Assert.Equal(JsonValueKind.Null, selection.GetProperty("assemblyArguments").ValueKind);
        AssertHolderAuditInputs(output.Root, selection);
    }

    [Fact]
    public async Task OmitsHolderSetupWhenThePointCannotBeStoredInXml()
    {
        if (!OperatingSystem.IsWindows()) return;
        var member = GroupMember(SourcePose);
        BinaryPrimitives.WriteDoubleLittleEndian(member.AsSpan(member.Length - PointSnapSize + 1), 1e40);
        using var package = new Package(sharedModel: member);
        using var output = await Create(package, Bindings("fixed"), holderSnaps: HolderSnaps(Fixed, 0, Rotating, 0));
        var selection = output.Root.GetProperty("holderSelection");
        Assert.Equal(JsonValueKind.Null, selection.GetProperty("setup").ValueKind);
        Assert.Equal(JsonValueKind.Null, selection.GetProperty("assemblyArguments").ValueKind);
        Assert.Equal(JsonValueKind.Null, selection.GetProperty("localization").GetProperty("xmlCandidate").ValueKind);
        Assert.Equal(0, selection.GetProperty("imageSnaps").GetProperty("lathe7").GetProperty("index").GetInt32());
        AssertHolderAuditInputs(output.Root, selection);
    }

    [Fact]
    public async Task RejectsHolderSnapFromTheWrongBranch()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package();
        var error = await Assert.ThrowsAsync<McpException>(async () =>
        {
            using var output = await Create(package, Bindings("fixed"), holderSnaps: HolderSnaps(Rotating, 0, Fixed, 0));
        });
        Assert.Equal("SWISS_HOLDER_SNAP_SOURCE", error.Message);
    }

    private static void AssertHolderAuditInputs(JsonElement response, JsonElement selection)
    {
        var images = response.GetProperty("images");
        Assert.Equal(2, images.GetArrayLength());
        var expectedAuditInputs = JsonSerializer.SerializeToElement(new
        {
            expectedImages = images.EnumerateArray().Select(image => new
            {
                parentId = image.GetProperty("parentId").GetString(),
                sha256 = image.GetProperty("sha256").GetString()
            }).ToArray(),
            swissHolderSnaps = selection.GetProperty("imageSnaps")
        });
        Assert.True(JsonElement.DeepEquals(expectedAuditInputs, selection.GetProperty("auditInputs")));
    }

    private static JsonElement HolderSnaps(string latheNode, int latheIndex, string axialNode, int axialIndex) =>
        JsonSerializer.SerializeToElement(new
        {
            lathe7 = new { nodeId = latheNode, index = latheIndex },
            axial11 = new { nodeId = axialNode, index = axialIndex }
        });

    [Fact]
    public void RepeatedUnboxedMembersKeepDuplicatesAndRespectTheOutputLimit()
    {
        byte[] mesh = MeshWithSnap([[0,0,0], [1,0,0], [0,1,0]], SourcePose, [1,0,0], 1);
        byte[] unboxed = [.. mesh[..105], .. mesh[170..]];
        byte[] expected = ExpectedPair(unboxed, unboxed, 234);
        Assert.Equal(expected, SwissOsdGroup.Combine([unboxed, unboxed], default));

        byte[] large = [.. unboxed[..234], .. Enumerable.Repeat(unboxed[234..], 1024).SelectMany(b => b)];
        var error = Assert.Throws<McpException>(() =>
            SwissOsdGroup.Combine(Enumerable.Repeat(large, 256).ToArray(), default));
        Assert.Equal("SWISS_OSD_GROUP_SIZE", error.Message);
    }

    [Theory]
    [InlineData("color")]
    [InlineData("normal")]
    [InlineData("shade")]
    [InlineData("odd-line")]
    [InlineData("box-tail")]
    [InlineData("bounds")]
    [InlineData("header")]
    public void RejectsUnsupportedGroupedStreams(string change)
    {
        byte[] mesh = MeshWithSnap([[0,0,0], [1,0,0], [0,1,0]], SourcePose, [1,0,0], 1);
        byte[] second = (byte[])mesh.Clone();
        int color = MeshPayloadOffset + 2;
        int normal = color + 13 + 5;
        int lineVertex = normal + 4 * 13 + 1 + 2 + 5;
        switch (change)
        {
            case "color": second = [.. mesh[..color], .. mesh[(color + 13)..]]; break;
            case "normal": second = [.. mesh[..normal], .. mesh[(normal + 13)..]]; break;
            case "shade": second = [.. mesh, 5, 0]; break;
            case "odd-line": second = [.. mesh[..lineVertex], .. mesh[(lineVertex + 13)..]]; break;
            case "box-tail": second[169] = 1; break;
            case "bounds": BinaryPrimitives.WriteDoubleLittleEndian(second.AsSpan(106), 0.1); break;
            case "header": second[90] = 1; break;
        }
        var error = Assert.Throws<McpException>(() => SwissOsdGroup.Combine([mesh, second], default));
        Assert.Equal("SWISS_OSD_GROUP_PROFILE", error.Message);
    }

    [Fact]
    public async Task RejectsGroupWithDifferentMatrices()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = GroupingPackage(differentMatrix: true);
        await AssertGroupingError(package, Bindings("fixed", 3), "SWISS_OSD_GROUP_MATRIX", groupByBranch: true);
    }

    [Fact]
    public async Task RebasesTranslationsIntoTheFirstManifestMembersFrame()
    {
        if (!OperatingSystem.IsWindows()) return;
        double[] secondPose = [1,0,0,5, 0,1,0,-10, 0,0,1,17, 0,0,0,1];
        using var package = GroupingPackage(secondPose: secondPose);
        using var output = await Create(package, Bindings("fixed", 3), groupByBranch: true,
            rebaseTranslations: true, identityAssembly: true);

        JsonElement[] images = output.Root.GetProperty("images").EnumerateArray().ToArray();
        JsonElement rotating = Assert.Single(images, image => image.GetProperty("branch").GetString() == "rotating");
        JsonElement fixedImage = Assert.Single(images, image => image.GetProperty("branch").GetString() == "fixed");
        AssertTranslation(Assert.Single(rotating.GetProperty("sources").EnumerateArray()), Rotating, [0, 0, 0]);
        Assert.Collection(fixedImage.GetProperty("sources").EnumerateArray(),
            source => AssertTranslation(source, Fixed, [0, 0, 0]),
            source => AssertTranslation(source, Extra, [2, -3, 6]));

        byte[] first = package.ReadModel("first.osd");
        byte[] second = package.ReadModel("second.osd");
        double[] union = [-4, -4, 1, 8, 5, 8];
        for (int i = 0; i < union.Length; i++)
            BinaryPrimitives.WriteDoubleLittleEndian(first.AsSpan(106 + i * sizeof(double)), union[i]);

        float[] delta = [2, -3, 6];
        int mode = 0, surfaces = 0, lines = 0;
        for (int offset = MeshPayloadOffset; offset < second.Length; offset = MachineTools.NextRecord(second, offset))
        {
            if (second[offset] == 0)
                mode = BinaryPrimitives.ReadInt32LittleEndian(second.AsSpan(offset + 1));
            if (second[offset] != 3) continue;
            if (mode == 4) surfaces++;
            if (mode == 1) lines++;
            for (int i = 0; i < 3; i++)
            {
                var coordinate = second.AsSpan(offset + 1 + i * sizeof(float));
                BinaryPrimitives.WriteSingleLittleEndian(coordinate,
                    BinaryPrimitives.ReadSingleLittleEndian(coordinate) + delta[i]);
            }
        }
        Assert.Equal(3, surfaces);
        Assert.Equal(6, lines);

        double[] snap = [9, -3, 6];
        for (int i = 0; i < snap.Length; i++)
            BinaryPrimitives.WriteDoubleLittleEndian(second.AsSpan(second.Length - PointSnapSize + 1 + i * sizeof(double)),
                snap[i]);
        byte[] snapRecords = [.. first[^PointSnapSize..], .. second[^PointSnapSize..]];
        AssertGroupedImage(output, fixedImage, "AxisX1", "ok", SourcePose, 2, Digest(snapRecords));
        byte[] expected = ExpectedPair(first, second);
        Assert.Equal(expected, File.ReadAllBytes(Path.Combine(output.Directory, "AxisX1.osd")));
    }

    [Fact]
    public void RebasesTranslationsForAllProperSignedPermutationRotations()
    {
        double[] worldDelta = [5, -12, 19];
        foreach (var (rows, signs) in ProperSignedPermutations())
        {
            byte[] first = GroupMember(PermutationPose(rows, signs, 3, -7, 11));
            byte[] second = GroupMember(PermutationPose(rows, signs, 8, -19, 30));

            byte[] result = SwissOsdGroup.Combine([first, second], default, true, out var translations);

            double[] expected = rows.Select((row, column) => signs[column] * worldDelta[row]).ToArray();
            Assert.Collection(translations,
                firstTranslation => Assert.Equal([0d, 0d, 0d], firstTranslation),
                secondTranslation => Assert.Equal(expected, secondTranslation));
            Assert.Equal(first[MeshMatrixOffset..MeshPayloadOffset], result[MeshMatrixOffset..MeshPayloadOffset]);
        }
    }

    [Fact]
    public void RebasesTranslationsAndOrientationsForEveryPairOfProperSignedPermutations()
    {
        var permutations = ProperSignedPermutations().ToArray();
        Assert.Equal(24, permutations.Length);
        double[] worldDelta = [5, -12, 19];
        foreach (var (firstRows, firstSigns) in permutations)
        foreach (var (secondRows, secondSigns) in permutations)
        {
            byte[] first = GroupMember(PermutationPose(firstRows, firstSigns, 3, -7, 11));
            byte[] second = GroupMember(PermutationPose(secondRows, secondSigns, 8, -19, 30));

            byte[] result = SwissOsdGroup.Combine([first, second], default, true, true,
                out var translations, out var rotations);

            double[] expectedRotation = new double[9];
            for (int column = 0; column < 3; column++)
            {
                int row = Array.IndexOf(firstRows, secondRows[column]);
                expectedRotation[3 * row + column] = firstSigns[row] * secondSigns[column];
            }
            double[] expectedTranslation = firstRows.Select((row, column) => firstSigns[column] * worldDelta[row]).ToArray();
            Assert.Collection(translations,
                firstTranslation => Assert.Equal([0d, 0d, 0d], firstTranslation),
                secondTranslation => Assert.Equal(expectedTranslation, secondTranslation));
            Assert.Collection(rotations,
                firstRotation => Assert.Equal([1d, 0d, 0d, 0d, 1d, 0d, 0d, 0d, 1d], firstRotation),
                secondRotation => Assert.Equal(expectedRotation, secondRotation));
            Assert.Equal(first[MeshMatrixOffset..MeshPayloadOffset], result[MeshMatrixOffset..MeshPayloadOffset]);
        }
    }

    [Fact]
    public void RebasesMeshAndSnapPositionsAndNormalsIntoTheFirstMembersFrame()
    {
        byte[] first = GroupMember([0,-1,0,3, 1,0,0,-7, 0,0,1,11, 0,0,0,1]);
        byte[] second = GroupMember([0,-1,0,0, 0,0,-1,-5, 1,0,0,15, 0,0,0,1]);
        var transformedMesh = new OsdMesh([[2,3,4], [2,3,5], [2,4,4]], [[0, 1, 2]]);
        byte[] expectedMesh = OsdMeshWriter.Encode(transformedMesh, SourcePose, "The CAM", [1,0,0], default);

        byte[] result = SwissOsdGroup.Combine([first, second], default, true, true, out _, out _);

        Assert.Equal([0d, 0d, 0d, 2d, 4d, 5d], Enumerable.Range(0, 6).Select(i =>
            BinaryPrimitives.ReadDoubleLittleEndian(result.AsSpan(106 + i * sizeof(double)))));
        byte[] expected = ExpectedPair(first, [.. expectedMesh, .. result[^PointSnapSize..]]);
        Assert.Equal(expected.Length, result.Length);
        for (int i = MeshPayloadOffset; i < expected.Length; i = MachineTools.NextRecord(expected, i))
        {
            Assert.Equal(expected[i], result[i]);
            if (expected[i] is not (2 or 3)) continue;
            for (int field = 1; field < 1 + 3 * sizeof(float); field += sizeof(float))
                Assert.Equal(BinaryPrimitives.ReadSingleLittleEndian(expected.AsSpan(i + field)),
                    BinaryPrimitives.ReadSingleLittleEndian(result.AsSpan(i + field)));
        }
        Assert.Equal(8, result[^PointSnapSize]);
        Assert.Equal([2d, 3d, 5d, 0d, 0d, 1d], Enumerable.Range(0, 6).Select(i =>
            BinaryPrimitives.ReadDoubleLittleEndian(result.AsSpan(result.Length - PointSnapSize + 1 + i * sizeof(double)))));
    }

    [Theory]
    [InlineData(0.6, -0.8, 0.8, 1)]
    [InlineData(0, -0.9999999999999999, 1, 1)]
    public void OrientationRebasingAcceptsRigidRotationsWithinTolerance(double cosine, double xy, double yx, double zz)
    {
        byte[] first = GroupMember(SourcePose);
        byte[] second = GroupMember([cosine,xy,0,3, yx,cosine,0,-7, 0,0,zz,11, 0,0,0,1]);
        var merged = SwissOsdGroup.Combine([first, second], default, true, true, out var offsets, out var rotations);
        Assert.Equal([cosine,xy,0d, yx,cosine,0d, 0d,0d,zz], rotations[1]);
        Assert.Equal([0d,0d,0d], offsets[1]);
        var summary = OsdExchange.Read(merged, default, out _);
        Assert.Equal(6, summary.surfaceVertices);
        Assert.Equal(2, summary.snapCount);
        Assert.Equal(SourcePose, summary.matrixRowMajor);
    }

    [Theory]
    [InlineData(0, -1, 1, -1)]
    [InlineData(0.6, -0.8, 0.8, -1)]
    [InlineData(0, -0.999, 1, 1)]
    [InlineData(0.6, -0.7, 0.8, 1)]
    public void OrientationRebasingRejectsUnsupportedRotations(double cosine, double xy, double yx, double zz)
    {
        byte[] first = GroupMember(SourcePose);
        byte[] second = GroupMember([cosine,xy,0,3, yx,cosine,0,-7, 0,0,zz,11, 0,0,0,1]);

        var error = Assert.Throws<McpException>(() =>
            SwissOsdGroup.Combine([first, second], default, true, true, out _, out _));
        Assert.Equal("SWISS_OSD_GROUP_MATRIX", error.Message);
    }

    [Fact]
    public void OrientationRebasingRejectsInexactFloatCoordinates()
    {
        byte[] first = GroupMember(SourcePose);
        byte[] second = GroupMember([0,0,-1,3, 0,1,0,-7, 1,0,0,11 + Math.ScaleB(1, -24), 0,0,0,1]);

        var error = Assert.Throws<McpException>(() =>
            SwissOsdGroup.Combine([first, second], default, true, true, out _, out _));
        Assert.Equal("SWISS_OSD_GROUP_PRECISION", error.Message);
    }

    private static IEnumerable<(int[] Rows, int[] Signs)> ProperSignedPermutations()
    {
        int[][] even = [[0, 1, 2], [1, 2, 0], [2, 0, 1]];
        int[][] odd = [[0, 2, 1], [1, 0, 2], [2, 1, 0]];
        foreach (var (permutations, parity) in new[] { (even, 1), (odd, -1) })
        foreach (int[] rows in permutations)
        foreach (int xSign in new[] { 1, -1 })
        foreach (int ySign in new[] { 1, -1 })
            yield return (rows, [xSign, ySign, parity * xSign * ySign]);
    }

    private static double[] PermutationPose(int[] rows, int[] signs, double x, double y, double z)
    {
        double[] pose = [0,0,0,x, 0,0,0,y, 0,0,0,z, 0,0,0,1];
        for (int column = 0; column < 3; column++)
            pose[4 * rows[column] + column] = signs[column];
        return pose;
    }

    [Theory]
    [InlineData("reflection")]
    [InlineData("different rotations")]
    [InlineData("near permutation")]
    [InlineData("shared oblique rotation")]
    [InlineData("non-affine")]
    public void RebasingRejectsUnsupportedMatricesInCombine(string change)
    {
        double[] firstPose = [0,-1,0,3, 1,0,0,-7, 0,0,1,11, 0,0,0,1];
        double[] secondPose = [.. firstPose];
        secondPose[3] = 8;
        switch (change)
        {
            case "reflection":
                firstPose[10] = secondPose[10] = -1;
                break;
            case "different rotations":
                secondPose[1] = 1;
                secondPose[4] = -1;
                break;
            case "near permutation":
                firstPose[1] = secondPose[1] = Math.BitIncrement(-1d);
                break;
            case "shared oblique rotation":
                firstPose[0] = secondPose[0] = firstPose[5] = secondPose[5] = 0.6;
                firstPose[1] = secondPose[1] = -0.8;
                firstPose[4] = secondPose[4] = 0.8;
                break;
            case "non-affine":
                firstPose[12] = secondPose[12] = 1;
                break;
        }
        byte[] first = GroupMember(firstPose);
        byte[] second = GroupMember(secondPose);

        var error = Assert.Throws<McpException>(() => SwissOsdGroup.Combine([first, second], default, true, out _));
        Assert.Equal("SWISS_OSD_GROUP_MATRIX", error.Message);
    }

    [Fact]
    public void RebasingPreservesIdenticalMatricesWithAnArbitraryRotation()
    {
        double[] pose = [0.6,-0.8,0,3, 0.8,0.6,0,-7, 0,0,1,11, 0,0,0,1];
        byte[] member = GroupMember(pose);

        byte[] result = SwissOsdGroup.Combine([member, member], default, true, out var translations);

        byte[] expected = ExpectedPair(member, member);
        Assert.Equal(expected, result);
        Assert.Collection(translations,
            firstTranslation => Assert.Equal([0d, 0d, 0d], firstTranslation),
            secondTranslation => Assert.Equal([0d, 0d, 0d], secondTranslation));
    }

    // Each fixture has one RGB, one triangle with its normal, three edges and one Snap.
    private static byte[] ExpectedPair(byte[] a, byte[] b, int start = MeshPayloadOffset)
    {
        int color = start + 2;
        int split = color + 13 + 5 + 4 * 13 + 1;
        return [.. a[..color], .. a[color..split], .. b[color..split], 5, 0,
            .. a[color..(color + 13)], .. a[(split + 2)..^PointSnapSize],
            .. b[color..(color + 13)], .. b[(split + 2)..^PointSnapSize],
            .. a[^PointSnapSize..], .. b[^PointSnapSize..]];
    }

    private static byte[] GroupMember(double[] pose)
    {
        byte[] member = MeshWithSnap([[0,0,0], [1,0,0], [0,1,0]], SourcePose, [1,0,0], 1);
        WriteMatrix(member, MeshMatrixOffset, pose);
        return member;
    }

    [Fact]
    public async Task ReorientationRequiresBothFlagsBeforeReadingTheManifest()
    {
        var noGroup = await Assert.ThrowsAsync<McpException>(() =>
            OsdTools.CreateSwissOsdImages("", "", default, default, default, rebaseOrientations: true));
        Assert.Equal("SWISS_OSD_GROUP_REQUIRED", noGroup.Message);
        var noTranslation = await Assert.ThrowsAsync<McpException>(() =>
            OsdTools.AssembleSwissOsdPackage("", "", default, default, default,
                groupByBranch: true, rebaseOrientations: true));
        Assert.Equal("SWISS_OSD_TRANSLATIONS_REQUIRED", noTranslation.Message);
    }

    [Fact]
    public void ReorientationRotatesSnapAtTheSameOriginAndChecksLocalFrame()
    {
        double[] turned = [0,-1,0,3, 1,0,0,-7, 0,0,1,11, 0,0,0,1];
        var result = SwissOsdGroup.Combine([GroupMember(SourcePose), GroupMember(turned)], default, true, true,
            out var translations, out var rotations);
        Assert.Equal([0d, 0d, 0d], translations[1]);
        Assert.Equal([0d, 1d, 0d, 0d, 1d, 0d], Enumerable.Range(0, 6).Select(i =>
            BinaryPrimitives.ReadDoubleLittleEndian(result.AsSpan(result.Length - PointSnapSize + 1 + i * sizeof(double)))));
        SwissOsdGroup.CheckLocalRotations([SourcePose, turned], rotations);
        var error = Assert.Throws<McpException>(() =>
            SwissOsdGroup.CheckLocalRotations([SourcePose, SourcePose], rotations));
        Assert.Equal("SWISS_OSD_GROUP_PRECISION", error.Message);
    }

    [Fact]
    public async Task RequiresGroupingBeforeReadingTheManifest()
    {
        var error = await Assert.ThrowsAsync<McpException>(async () =>
            await OsdTools.CreateSwissOsdImages("", "", default, default, default, rebaseTranslations: true));
        Assert.Equal("SWISS_OSD_GROUP_REQUIRED", error.Message);
    }

    [Fact]
    public async Task RebasingRejectsSeparationLostDuringLocalization()
    {
        if (!OperatingSystem.IsWindows()) return;
        double[] first = [.. SourcePose], second = [.. SourcePose];
        first[11] = Math.ScaleB(1, 54);
        second[11] = first[11] + 4;
        // Adding the assembly offset of 30 rounds both local translations to 2^54 + 32.
        using var package = GroupingPackage(firstPose: first, secondPose: second);
        await AssertGroupingError(package, Bindings("fixed", 3), "SWISS_OSD_GROUP_PRECISION",
            groupByBranch: true, rebaseTranslations: true);
    }

    [Fact]
    public async Task RebasingRejectsMatricesWithRotation()
    {
        if (!OperatingSystem.IsWindows()) return;
        double[] rotatedSecond = [0,-1,0,4, 1,0,0,-7, 0,0,1,11, 0,0,0,1];
        using var package = GroupingPackage(secondPose: rotatedSecond);
        await AssertGroupingError(package, Bindings("fixed", 3), "SWISS_OSD_GROUP_MATRIX",
            groupByBranch: true, rebaseTranslations: true, identityAssembly: true);
    }

    [Theory]
    [InlineData("vertex")]
    [InlineData("box")]
    [InlineData("snap")]
    [InlineData("delta")]
    public async Task RebasingRejectsInexactCoordinateShifts(string coordinate)
    {
        if (!OperatingSystem.IsWindows()) return;
        const double large = 9007199254740992d;
        double[] firstPose = [.. SourcePose];
        double[] secondPose = [.. SourcePose];
        secondPose[3] += coordinate == "vertex" ? Math.ScaleB(1, -24) : 0.5;
        if (coordinate == "delta")
        {
            firstPose[3] = 2 * large;
            secondPose[3] = 1;
        }
        double[][] vertices = [[2, -1, -3], [6, 0, 2], [2, 8, 2]];
        if (coordinate == "box") vertices[1][0] = large;
        using var package = GroupingPackage(firstPose: firstPose, secondPose: secondPose, secondVertices: vertices,
            secondSnapX: coordinate == "snap" ? large : 7);
        await AssertGroupingError(package, Bindings("fixed", 3), "SWISS_OSD_GROUP_PRECISION",
            groupByBranch: true, rebaseTranslations: true, identityAssembly: true);
    }

    private static void AssertTranslation(JsonElement source, string node, double[] expected)
    {
        Assert.Equal(node, source.GetProperty("nodeId").GetString());
        Assert.Equal(expected, source.GetProperty("translationToGroupMm").EnumerateArray()
            .Select(value => value.GetDouble()));
    }

    [Fact]
    public async Task RejectsMetadataOnlyMemberOfMultiSourceGroup()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = GroupingPackage(emptySecond: true);
        await AssertGroupingError(package, Bindings("fixed", 3), "SWISS_OSD_GROUP_PROFILE", groupByBranch: true);
    }

    [Fact]
    public async Task RejectsGroupingWithoutBothBranches()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = GroupingPackage();
        var bindings = JsonSerializer.SerializeToElement(new[] { Extra, Fixed, Rotating }
            .Select(nodeId => new { nodeId, branch = "fixed" }));
        await AssertGroupingError(package, bindings, "SWISS_OSD_PAIR_REQUIRED", groupByBranch: true);
    }

    [Fact]
    public async Task RejectsMoreThanTwoOccurrencesWithoutGroupingOptIn()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = GroupingPackage();
        await AssertGroupingError(package, Bindings("fixed", 3), "SWISS_OSD_PAIR_REQUIRED");
    }

    private static async Task AssertGroupingError(Package package, JsonElement bindings, string expected,
        bool groupByBranch = false, bool rebaseTranslations = false, bool identityAssembly = false)
    {
        var error = await Assert.ThrowsAsync<McpException>(async () =>
        {
            using var output = await Create(package, bindings, groupByBranch: groupByBranch,
                rebaseTranslations: rebaseTranslations, identityAssembly: identityAssembly);
        });
        Assert.Equal(expected, error.Message);
    }

    private static Package GroupingPackage(bool emptySingleton = false, bool emptySecond = false,
        bool differentMatrix = false, double[]? firstPose = null, double[]? secondPose = null,
        double[][]? secondVertices = null,
        double secondSnapX = 7)
    {
        secondPose ??= [.. SourcePose];
        if (differentMatrix) secondPose[3] += 1;
        return new Package(emptySingleton ? SyntheticOsd([5, 0]) : SyntheticOsd(TriangleWithSnap()),
            MeshWithSnap([[-4, 2, 1], [1, 2, 1], [0, 3, 5]], firstPose ?? SourcePose, [0.25, 0.5, 0.75], 2),
            emptySecond ? SyntheticOsd([5, 0]) :
                MeshWithSnap(secondVertices ?? [[2, -1, -3], [6, 0, 2], [2, 8, 2]],
                    secondPose, [0.75, 0.5, 0.25], secondSnapX));
    }

    private static byte[] MeshWithSnap(double[][] vertices, double[] matrix, double[] color, double snapX)
    {
        byte[] mesh = OsdMeshWriter.Encode(new OsdMesh(vertices, [[0, 1, 2]]), matrix, "The CAM", color, default);
        byte[] point = TriangleWithSnap()[^PointSnapSize..];
        BinaryPrimitives.WriteDoubleLittleEndian(point.AsSpan(1), snapX);
        return [.. mesh, .. point];
    }

    private static void AssertSource(JsonElement source, string node, string model, byte[] bytes,
        string status, int snaps)
    {
        Assert.Equal(node, source.GetProperty("nodeId").GetString());
        Assert.Equal(model, source.GetProperty("sourceModel").GetString());
        Assert.Equal(Digest(bytes), source.GetProperty("sourceOsdSha256").GetString());
        Assert.Equal(status, source.GetProperty("status").GetString());
        Assert.Equal(snaps, source.GetProperty("snapCount").GetInt32());
    }

    private static void AssertGroupedImage(Output output, JsonElement image, string parent, string status,
        double[] expectedMatrix, int snapCount, string? snapHash)
    {
        Assert.Equal(parent, image.GetProperty("parentId").GetString());
        Assert.Equal(parent + ".osd", image.GetProperty("model").GetString());
        Assert.Equal(status, image.GetProperty("status").GetString());
        Assert.Equal(snapCount, image.GetProperty("snapCount").GetInt32());
        Assert.Equal(expectedMatrix, image.GetProperty("localMatrixRowMajor").EnumerateArray()
            .Select(value => value.GetDouble()));
        byte[] file = File.ReadAllBytes(Path.Combine(output.Directory, parent + ".osd"));
        Assert.Equal(Digest(file), image.GetProperty("sha256").GetString());
        JsonElement snaps = image.GetProperty("snaps");
        Assert.Equal(snapCount, snaps.GetProperty("points").GetInt32());
        Assert.Equal(0, snaps.GetProperty("lines").GetInt32());
        Assert.Equal(0, snaps.GetProperty("arcs").GetInt32());
        Assert.Equal(snapHash, snaps.GetProperty("rawSha256").GetString());
    }

    private static async Task<Output> Create(Package package, JsonElement bindings,
        int initial = 0, int design = 0, bool groupByBranch = false, bool rebaseTranslations = false,
        bool identityAssembly = false, JsonElement? holderSnaps = null, bool checkSeparation = false,
        double[]? swissHeadAnglesDeg = null, SwissTools.HolderPositions? positions = null)
    {
        var (setup, assemblyToX1) = Inputs(initial, design, identityAssembly, positions);
        return new Output(await OsdTools.CreateSwissOsdImages(package.ManifestPath, package.Pin,
            setup, assemblyToX1, bindings, groupByBranch: groupByBranch, rebaseTranslations: rebaseTranslations,
            holderSnaps: holderSnaps, checkSeparation: checkSeparation, swissHeadAnglesDeg: swissHeadAnglesDeg));
    }

    private static double[] ReadVector(JsonElement vector) =>
        vector.EnumerateArray().Select(value => value.GetDouble()).ToArray();

    private static void AssertHolderFrames(JsonElement head, double angle, double effective, double[] axial11)
    {
        Assert.Equal("X1", head.GetProperty("frame").GetString());
        Assert.Equal("mm", head.GetProperty("units").GetString());
        Assert.Equal(angle, head.GetProperty("angleDeg").GetDouble());
        Assert.Equal(effective, head.GetProperty("effectiveDeg").GetDouble());
        var holders = head.GetProperty("holders");
        Assert.Equal([0d,0,1,4, -1,0,0,-2, 0,-1,0,3, 0,0,0,1],
            ReadVector(holders.GetProperty("lathe7")));
        var actualAxial11 = ReadVector(holders.GetProperty("axial11"));
        Assert.Equal(axial11.Length, actualAxial11.Length);
        for (int i = 0; i < axial11.Length; i++)
            Assert.Equal(axial11[i], actualAxial11[i], precision: 8);
    }

    private static void AssertBounds(JsonElement bounds, double[] min, double[] max)
    {
        Assert.Equal(2, bounds.GetArrayLength());
        Assert.Equal(min, ReadVector(bounds[0]));
        Assert.Equal(max, ReadVector(bounds[1]));
    }

    private static (JsonElement Setup, JsonElement AssemblyToX1) Inputs(int initial, int design, bool identityAssembly,
        SwissTools.HolderPositions? positions = null)
    {
        var setup = JsonSerializer.SerializeToNode(new
        {
            initialDeg = initial,
            designDeg = design,
            centerInX1Mm = new[] { 8, -2, 5 },
            thicknessMm = 7
        })!.AsObject();
        if (positions != null)
            setup["holderPositionsMm"] = JsonSerializer.SerializeToNode(positions, JsonSerializerOptions.Web);
        var assemblyToX1 = JsonSerializer.SerializeToElement(new
        {
            frame = "X1",
            units = "mm",
            matrixRowMajor = identityAssembly ? new[] { 1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1 }
                : new[] { 0,-1,0,10, 1,0,0,20, 0,0,1,30, 0,0,0,1 }
        });
        return (JsonSerializer.SerializeToElement(setup), assemblyToX1);
    }

    private static JsonElement Bindings(string secondBranch, int count = 2)
    {
        var bindings = new[]
        {
            new { nodeId = Rotating, branch = "rotating" },
            new { nodeId = Fixed, branch = secondBranch },
            new { nodeId = Extra, branch = "fixed" }
        };
        return JsonSerializer.SerializeToElement(bindings.Take(count).Reverse());
    }

    private static void AssertImage(Output output, JsonElement image, byte[] source, string node,
        string branch, string parent, double[] expected, string status, int snaps)
    {
        Assert.Equal(node, image.GetProperty("nodeId").GetString());
        Assert.Equal(branch, image.GetProperty("branch").GetString());
        Assert.Equal(parent, image.GetProperty("parentId").GetString());
        Assert.Equal(parent + ".osd", image.GetProperty("model").GetString());
        Assert.Equal(status, image.GetProperty("status").GetString());
        Assert.Equal(snaps, image.GetProperty("snapCount").GetInt32());
        Assert.Equal(Digest(source), image.GetProperty("sourceOsdSha256").GetString());
        byte[] file = File.ReadAllBytes(Path.Combine(output.Directory, parent + ".osd"));
        Assert.Equal(Digest(file), image.GetProperty("sha256").GetString());
        Assert.Equal(source[..106], file[..106]);
        Assert.Equal(source[234..], file[234..]);
        JsonElement matrix = image.GetProperty("localMatrixRowMajor");
        Assert.Equal(16, matrix.GetArrayLength());
        for (int row = 0; row < 4; row++)
            for (int column = 0; column < 4; column++)
            {
                double value = expected[4 * row + column];
                Assert.Equal(value, matrix[4 * row + column].GetDouble(), precision: 8);
                Assert.Equal(value, BinaryPrimitives.ReadDoubleLittleEndian(
                    file.AsSpan(106 + (4 * column + row) * sizeof(double))), precision: 8);
            }
    }

    private sealed class Output(string response) : IDisposable
    {
        private readonly JsonDocument document = JsonDocument.Parse(response);
        public JsonElement Root => document.RootElement;
        public string Directory => Root.GetProperty("directory").GetString()!;

        public void Dispose()
        {
            try
            {
                var folder = new DirectoryInfo(Directory);
                if (!folder.Name.StartsWith("MachineMakerSwissImages-", StringComparison.Ordinal) ||
                    !string.Equals(folder.Parent?.FullName, new DirectoryInfo(Path.GetTempPath()).FullName.TrimEnd('\\', '/'),
                        StringComparison.OrdinalIgnoreCase) || folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Unexpected test output directory.");
                File.Delete(Path.Combine(folder.FullName, "AxisX1.osd"));
                File.Delete(Path.Combine(folder.FullName, "AxisB.osd"));
                folder.Delete();
            }
            finally { document.Dispose(); }
        }
    }

    private sealed record Node(string Id, string? Parent, string Name, string? Model);

    private sealed class Package : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("mm-swiss-osd-images-test-");
        public string ManifestPath => Path.Combine(directory.FullName, "assembly.mm.json");
        public string ModelPath => Path.Combine(directory.FullName, "shared.osd");
        public string Pin { get; }
        public byte[] ReadModel(string model) => File.ReadAllBytes(Path.Combine(directory.FullName, model));
        public byte[] Triangle { get; } = SyntheticOsd(TriangleWithSnap());
        public byte[] Metadata { get; } = SyntheticOsd([5, 0]);

        public Package(int count = 2, bool metadataOnly = false, byte[]? sharedModel = null)
        {
            File.WriteAllBytes(ModelPath, sharedModel ?? Triangle);
            if (metadataOnly) File.WriteAllBytes(Path.Combine(directory.FullName, "metadata.osd"), Metadata);
            Node[] occurrences =
            [
                new(Rotating, "", "Поворотная деталь", "shared.osd"),
                new(Fixed, Rotating, "Неподвижная деталь", metadataOnly ? "metadata.osd" : "shared.osd"),
                new(Extra, "", "Дополнительная деталь", "shared.osd")
            ];
            Pin = WriteManifest(occurrences.Take(count));
        }

        public Package(byte[] singleton, byte[] first, byte[] second)
        {
            File.WriteAllBytes(ModelPath, singleton);
            File.WriteAllBytes(Path.Combine(directory.FullName, "first.osd"), first);
            File.WriteAllBytes(Path.Combine(directory.FullName, "second.osd"), second);
            Pin = WriteManifest([
                new(Rotating, "", "Поворотная деталь", "shared.osd"),
                new(Fixed, Rotating, "Неподвижная деталь", "first.osd"),
                new(Extra, "", "Дополнительная деталь", "second.osd")
            ]);
        }

        private string WriteManifest(IEnumerable<Node> occurrences)
        {
            Node[] nodes = [new("", null, "Сборка", null), .. occurrences];
            var models = nodes
                .Where(node => node.Model is not null)
                .Select(node => node.Model!)
                .Distinct()
                .Select(path => new
                {
                    path, sha256 = Digest(ReadModel(path)), ch = "not_requested"
                });
            byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
                new { schema = "mm.assembly/1", units = "mm", nodes, models, diagnostics = Array.Empty<object>() },
                JsonSerializerOptions.Web);
            File.WriteAllBytes(ManifestPath, manifest);
            return Digest(manifest);
        }

        public void Dispose() => directory.Delete(recursive: true);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] SyntheticOsd(byte[] payload)
    {
        byte[] bytes = new byte[234 + payload.Length];
        "+ The CAM: OpenGL stream file (version 2.00)"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(101), 2);
        bytes[105] = 7;
        WriteMatrix(bytes, 106, SourcePose);
        payload.CopyTo(bytes, 234);
        return bytes;
    }

    private static void WriteMatrix(byte[] bytes, int offset, double[] matrix)
    {
        for (int row = 0; row < 4; row++)
            for (int column = 0; column < 4; column++)
                BinaryPrimitives.WriteDoubleLittleEndian(
                    bytes.AsSpan(offset + (4 * column + row) * sizeof(double)), matrix[4 * row + column]);
    }

    private static byte[] TriangleWithSnap()
    {
        const int primitiveLength = 5 + 13 * 3 + 1;
        byte[] bytes = new byte[primitiveLength + PointSnapSize];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), 4);
        for (int vertex = 0; vertex < 3; vertex++)
        {
            int offset = 5 + 13 * vertex;
            bytes[offset] = 3;
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 1), vertex == 1 ? 1 : 0);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 5), vertex == 2 ? 1 : 0);
        }
        bytes[primitiveLength - 1] = 1;
        bytes[primitiveLength] = 8;
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(primitiveLength + 1), 2);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(primitiveLength + 25), 1);
        return bytes;
    }
}
