using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class MachineImagePinTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-image-pins-");
    private const string Pair = """
        <Schema>
          <AxisX1><ImageFile DefaultValue="x1.osd"/></AxisX1>
          <AxisB><ImageFile DefaultValue="b.osd"/></AxisB>
        </Schema>
        """;

    [Fact]
    public async Task OmitsComparisonWithoutPinsAndMatchesBothRequestedImages()
    {
        if (!OperatingSystem.IsWindows()) return;
        var images = WriteImages();
        var machine = WriteMachine(Pair);
        Assert.False((await Audit(machine)).TryGetProperty("imageComparison", out _));
        var report = await Audit(machine, [new("AxisX1", OsdTools.Hash(images[0])), new("AxisB", OsdTools.Hash(images[1]))]);
        Assert.Empty(Differences(report, 2, 2).EnumerateArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetectsReplacementAndSwapWithoutChangingXml(bool swap)
    {
        if (!OperatingSystem.IsWindows()) return;
        var images = WriteImages();
        var machine = WriteMachine(Pair);
        string fixedHash = OsdTools.Hash(images[0]);
        string rotatingHash = OsdTools.Hash(images[1]);
        MachineImagePin[] pins = [new("AxisB", rotatingHash), new("AxisX1", fixedHash)];
        Assert.Empty(Differences(await Audit(machine, pins), 2, 2).EnumerateArray());

        File.WriteAllBytes(Path.Combine(folder.FullName, "x1.osd"), images[1]);
        if (swap)
            File.WriteAllBytes(Path.Combine(folder.FullName, "b.osd"), images[0]);

        var differences = Differences(await Audit(machine, pins), 2, swap ? 0 : 1);
        if (swap)
            AssertDifference(differences[0], "AxisB", "sha256_mismatch", rotatingHash, fixedHash);
        AssertDifference(differences[swap ? 1 : 0], "AxisX1", "sha256_mismatch", fixedHash, rotatingHash);
    }

    [Fact]
    public async Task DetectsMovedBranchAndWrongSchemaIndexWithUnchangedImageHashes()
    {
        if (!OperatingSystem.IsWindows()) return;
        var images = WriteImages();
        string fixedHash = OsdTools.Hash(images[0]);
        string rotatingHash = OsdTools.Hash(images[1]);
        const string xml = """
            <Schema>
              <AxisY1>
                <AxisX1>
                  <ImageFile DefaultValue="x1.osd"/>
                  <AxisB><ImageFile DefaultValue="b.osd"/></AxisB>
                </AxisX1>
              </AxisY1>
            </Schema>
            """;
        MachineImagePin[] pins =
        [
            new("AxisX1", fixedHash, ["Schema", "AxisY1", "AxisX1"]),
            new("AxisB", rotatingHash, ["Schema", "AxisY1", "AxisX1", "AxisB"], 0)
        ];
        var original = WriteMachine(xml);
        Assert.Empty(Differences(await Audit(original, pins), 2, 2).EnumerateArray());

        var moved = WriteMachine(xml.Replace(
            """<AxisB><ImageFile DefaultValue="b.osd"/></AxisB>""", "", StringComparison.Ordinal)
            .Replace(
                "</AxisY1>",
                """<Branch ID="Alternate"><AxisB><ImageFile DefaultValue="b.osd"/></AxisB></Branch></AxisY1>""",
                StringComparison.Ordinal));
        Assert.NotEqual(original.Digest, moved.Digest);
        var difference = Differences(await Audit(moved, pins), 2, 1)[0];
        AssertDifference(difference, "AxisB", "schema_path_mismatch", rotatingHash, rotatingHash);

        var hashesOnly = await Audit(moved, [new("AxisX1", fixedHash), new("AxisB", rotatingHash)]);
        Assert.Empty(Differences(hashesOnly, 2, 2).EnumerateArray());

        string[] movedPath = ["Schema", "AxisY1", "Alternate", "AxisB"];
        Assert.Empty(Differences(await Audit(moved, [new("AxisB", rotatingHash, movedPath)]), 1, 1).EnumerateArray());
        var wrongIndex = await Audit(moved, [new("AxisB", rotatingHash, movedPath, 1)]);
        AssertDifference(Differences(wrongIndex, 1, 0)[0], "AxisB", "schema_path_mismatch", rotatingHash, rotatingHash);
    }

    [Fact]
    public async Task ReportsPathsForMultipleSchemaRootsAndNullsOutsideSchema()
    {
        if (!OperatingSystem.IsWindows()) return;
        var images = WriteImages();
        var machine = WriteMachine("""
            <Machine>
              <AxisOutside><ImageFile DefaultValue="x1.osd"/></AxisOutside>
              <Schema>
                <Schema ID="Inner"><AxisY2><ImageFile/></AxisY2></Schema>
                <AxisX1><ImageFile DefaultValue="x1.osd"/></AxisX1>
              </Schema>
              <Schema/>
              <SCType ID="Schema">
                <SCType ID="AxisY1"><AxisB><ImageFile DefaultValue="b.osd"/></AxisB></SCType>
              </SCType>
            </Machine>
            """);
        string hash = OsdTools.Hash(images[0]);
        var report = await Audit(machine, [new("AxisOutside", hash, ["Schema", "AxisOutside"])]);
        AssertDifference(Differences(report, 1, 0)[0], "AxisOutside", "schema_path_mismatch", hash, hash);
        var links = report.GetProperty("links").EnumerateArray()
            .ToDictionary(link => link.GetProperty("parentId").GetString()!);
        Assert.Equal(JsonValueKind.Null, links["AxisOutside"].GetProperty("schemaPath").ValueKind);
        Assert.Equal(JsonValueKind.Null, links["AxisOutside"].GetProperty("schemaIndex").ValueKind);
        AssertSchemaLocation(links["AxisX1"], ["Schema", "AxisX1"], 0);
        AssertSchemaLocation(links["AxisY2"], ["Inner", "AxisY2"], 1);
        AssertSchemaLocation(links["AxisB"], ["Schema", "AxisY1", "AxisB"], 3);
    }

    [Fact]
    public async Task BoundsRepeatedSchemaAncestorsAcrossAllLinks()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ancestor = new string('A', 128);
        var images = string.Concat(Enumerable.Repeat("<ImageFile/>", 512));
        var machine = WriteMachine($"<Schema><SCType ID='{ancestor}'><AxisX1>{images}</AxisX1></SCType></Schema>");
        var error = await Assert.ThrowsAsync<McpException>(() => Audit(machine));
        Assert.Equal("MACHINE_SCHEMA_PATH_LIMIT", error.Message);
    }

    [Fact]
    public async Task ReportsMissingAndAmbiguousLinksAndUnavailableFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var images = WriteImages();
        var machine = WriteMachine("""
            <Schema>
              <AxisX1><ImageFile DefaultValue="x1.osd"/></AxisX1>
              <AxisX1><ImageFile DefaultValue="b.osd"/></AxisX1>
              <AxisB><ImageFile DefaultValue="missing.osd"/></AxisB>
            </Schema>
            """);
        string digest = OsdTools.Hash(images[0]);
        var report = await Audit(machine, [new("AxisZ", digest), new("AxisX1", digest), new("AxisB", digest)]);
        var differences = Differences(report, 3, 0);
        AssertDifference(differences[0], "AxisZ", "missing_link", digest, null);
        AssertDifference(differences[1], "AxisX1", "ambiguous_link", digest, null);
        AssertDifference(differences[2], "AxisB", "osd_unavailable", digest, null);
    }

    [Fact]
    public async Task MatchingHashDoesNotMakeAnInvalidImageUsable()
    {
        if (!OperatingSystem.IsWindows()) return;
        WriteImages();
        var machine = WriteMachine(Pair);
        byte[] broken = [1, 2, 3];
        File.WriteAllBytes(Path.Combine(folder.FullName, "b.osd"), broken);
        string hash = OsdTools.Hash(broken);
        var report = await Audit(machine, [new("AxisB", hash)]);
        AssertDifference(Differences(report, 1, 0)[0], "AxisB", "osd_unavailable", hash, hash);
    }

    [Fact]
    public async Task MatchesMetadataOnlyImageByDigest()
    {
        if (!OperatingSystem.IsWindows()) return;
        // The first 299 bytes contain the header, Box and Matrix.
        byte[] emptyImage = SwissControlPair.Create(default, default).Images[0][..299];
        File.WriteAllBytes(Path.Combine(folder.FullName, "x1.osd"), emptyImage);
        var machine = WriteMachine("""<AxisX1><ImageFile DefaultValue="x1.osd"/></AxisX1>""");
        var report = await Audit(machine, [new("AxisX1", OsdTools.Hash(emptyImage))]);
        Assert.Equal("metadata_only", report.GetProperty("links")[0].GetProperty("osd").GetProperty("status").GetString());
        Assert.Empty(Differences(report, 1, 1).EnumerateArray());
    }

    [Fact]
    public async Task RejectsInvalidPinsBeforeReadingFiles()
    {
        string digest = new('a', 64);
        MachineImagePin[][] invalid =
        [
            [],
            Enumerable.Range(0, 513).Select(i => new MachineImagePin($"N{i}", digest)).ToArray(),
            [null!],
            [new("AxisX1", digest), new("AxisX1", digest)],
            [new("", digest)],
            [new(" AxisX1", digest)],
            [new(new string('x', 256), digest)],
            [new("AxisX1", null!)],
            [new("AxisX1", digest[..63])],
            [new("AxisX1", digest + "a")],
            [new("AxisX1", digest.ToUpperInvariant())],
            [new("AxisX1", digest[..63] + "g")],
            [new("AxisX1", digest, [])],
            [new("AxisX1", digest, ["Schema", "", "AxisX1"])],
            [new("AxisX1", digest, ["Schema", " ", "AxisX1"])],
            [new("AxisX1", digest, ["Schema", "AxisB"])],
            [new("AxisX1", digest, ["Schema", "AxisX1"], -1)],
            [new("AxisX1", digest, SchemaIndex: 0)],
            [new("AxisX1", digest, ["Schema", "Left", "AxisX1"], 0),
             new("AxisX1", digest, ["Schema", "Right", "AxisX1"], 1)]
        ];
        foreach (var pins in invalid)
        {
            var error = await Assert.ThrowsAsync<McpException>(() =>
                OsdTools.AuditMachineFiles("", "", ["AxisX1"], expectedImages: pins));
            Assert.Equal("MACHINE_EXPECTED_IMAGES", error.Message);
        }
    }

    private static void AssertSchemaLocation(JsonElement link, string[] path, int index)
    {
        Assert.Equal(path, link.GetProperty("schemaPath").Deserialize<string[]>());
        Assert.Equal(index, link.GetProperty("schemaIndex").GetInt32());
    }

    private static JsonElement Differences(JsonElement report, int expectedCount, int matchedCount)
    {
        var comparison = report.GetProperty("imageComparison");
        Assert.False(report.GetProperty("complete").GetBoolean()); // No collision hulls in these examples.
        Assert.Equal(expectedCount == matchedCount, comparison.GetProperty("matches").GetBoolean());
        Assert.Equal(expectedCount, comparison.GetProperty("expectedCount").GetInt32());
        Assert.Equal(matchedCount, comparison.GetProperty("matchedCount").GetInt32());
        var differences = comparison.GetProperty("differences");
        Assert.Equal(expectedCount - matchedCount, differences.GetArrayLength());
        return differences;
    }

    private static void AssertDifference(JsonElement difference, string parentId, string status, string expected, string? actual)
    {
        Assert.Equal(parentId, difference.GetProperty("parentId").GetString());
        Assert.Equal(status, difference.GetProperty("status").GetString());
        Assert.Equal(expected, difference.GetProperty("expectedSha256").GetString());
        Assert.Equal(actual, difference.GetProperty("actualSha256").GetString());
    }

    private (string Path, string Digest) WriteMachine(string xml)
    {
        string path = Path.Combine(folder.FullName, "machine.xml");
        File.WriteAllText(path, xml);
        return (path, OsdTools.Hash(File.ReadAllBytes(path)));
    }

    private static async Task<JsonElement> Audit((string Path, string Digest) machine, MachineImagePin[]? pins = null)
    {
        string result = pins is null
            ? await OsdTools.AuditMachineFiles(machine.Path, machine.Digest, ["AxisX1"])
            : await OsdTools.AuditMachineFiles(machine.Path, machine.Digest, ["AxisX1"], expectedImages: pins);
        return JsonSerializer.Deserialize<JsonElement>(result);
    }

    private byte[][] WriteImages()
    {
        var images = SwissControlPair.Create(default, default).Images;
        File.WriteAllBytes(Path.Combine(folder.FullName, "x1.osd"), images[0]);
        File.WriteAllBytes(Path.Combine(folder.FullName, "b.osd"), images[1]);
        return images;
    }

    public void Dispose() => folder.Delete(recursive: true);
}
