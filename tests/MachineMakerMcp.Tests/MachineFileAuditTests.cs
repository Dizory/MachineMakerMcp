using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class MachineFileAuditTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-files-");
    private const string Pair = """
        <Schema>
          <AxisX1>
            <ImageFile DefaultValue="Images\body.osd" CHFileName="Images\body.ch"/>
            <AxisB><ImageFile CHFileName="Images/BODY.CH">Images/body.osd</ImageFile></AxisB>
          </AxisX1>
          <SCType ID="Optional"><ImageFile DefaultValue="empty.osd"/></SCType>
          <AxisZ><ImageFile /></AxisZ>
        </Schema>
        """;

    [Fact]
    public async Task ChecksEachOccurrenceAndCountsSharedFilesOnce()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (image, hull) = WritePair();
        var report = await Audit(Pair, "AxisB", "AxisX1");
        Assert.Equal("mm.machine-files/1", report.GetProperty("schema").GetString());
        Assert.True(report.GetProperty("complete").GetBoolean());
        Assert.False(report.GetProperty("shapeMatchChecked").GetBoolean());
        Assert.False(report.GetProperty("collisionsChecked").GetBoolean());
        Assert.Equal(image.Length + hull.Length + 299, report.GetProperty("uniqueBytes").GetInt32());
        var links = report.GetProperty("links");
        Assert.Equal(4, links.GetArrayLength());
        Assert.Equal("AxisB", links[1].GetProperty("parentId").GetString());
        Assert.Equal(4, links[1].GetProperty("osd").GetProperty("surfaceTriangles").GetInt32());
        Assert.Equal(OsdTools.Hash(image), links[0].GetProperty("osd").GetProperty("sha256").GetString());
        Assert.Equal(OsdTools.Hash(hull), links[1].GetProperty("ch").GetProperty("sha256").GetString());
        Assert.Equal(1, links[0].GetProperty("ch").GetProperty("hullData").GetProperty("hulls").GetInt32());
        Assert.True(links[0].GetProperty("ch").GetProperty("matchesOsdSibling").GetBoolean());
        Assert.True(links[1].GetProperty("ch").GetProperty("matchesOsdSibling").GetBoolean());
        Assert.Equal(JsonValueKind.Null, links[2].GetProperty("ch").GetProperty("matchesOsdSibling").ValueKind);
        Assert.Equal("metadata_only", links[2].GetProperty("osd").GetProperty("status").GetString());
        Assert.Equal("unassigned", links[3].GetProperty("ch").GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("Images/explicit.ch")]
    [InlineData("body.ch")]
    public async Task FlagsOtherHullPathsWithoutReadingAnUndeclaredSibling(string reference)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (_, hull) = WritePair();
        File.WriteAllBytes(Path.Combine(folder.FullName, reference), hull);
        File.WriteAllBytes(Path.Combine(folder.FullName, "Images", "body.ch"), [1, 2]);
        var xml = Pair.Replace(@"Images\body.ch", reference).Replace("Images/BODY.CH", reference);
        var report = await Audit(xml, "AxisX1", "AxisB");
        Assert.True(report.GetProperty("complete").GetBoolean());
        foreach (var link in report.GetProperty("links").EnumerateArray().Take(2))
        {
            var ch = link.GetProperty("ch");
            Assert.False(ch.GetProperty("matchesOsdSibling").GetBoolean());
            Assert.Equal(OsdTools.Hash(hull), ch.GetProperty("sha256").GetString());
            Assert.Equal(reference, ch.GetProperty("reference").GetString());
        }
    }

    [Fact]
    public async Task RequiresOneDirectLinkAndBothFilesForEachNamedBody()
    {
        if (!OperatingSystem.IsWindows()) return;
        WritePair();
        var report = await Audit(Pair.Replace(@" CHFileName=""Images\body.ch""", "")
            .Replace("<AxisZ>", "<AxisZ><AxisB><ImageFile/></AxisB>"),
            "AxisX1", "AxisB", "Optional", "axisx1", "Schema");
        Assert.False(report.GetProperty("complete").GetBoolean());
        Assert.Equal(["ch_required", "ambiguous_link", "osd_required", "missing_link", "missing_link"],
            report.GetProperty("requiredBodies").EnumerateArray().Select(body => body.GetProperty("status").GetString()));
    }

    [Theory]
    [InlineData("../outside.ch", "invalid_path")]
    [InlineData("Images/body.osd", "invalid_path")]
    [InlineData(@"C:\outside.ch", "invalid_path")]
    [InlineData("missing.ch", "missing")]
    [InlineData("bad.ch", "invalid_ch")]
    public async Task BrokenExtraLinkPreventsCompletionEvenWhenRequiredBodiesPass(string reference, string status)
    {
        if (!OperatingSystem.IsWindows()) return;
        WritePair();
        File.WriteAllBytes(Path.Combine(folder.FullName, "bad.ch"), [1, 2]);
        var report = await Audit(Pair.Replace("Images/BODY.CH", reference), "AxisX1");
        Assert.False(report.GetProperty("complete").GetBoolean());
        Assert.Equal("ok", report.GetProperty("requiredBodies")[0].GetProperty("status").GetString());
        var ch = report.GetProperty("links")[1].GetProperty("ch");
        Assert.Equal(status, ch.GetProperty("status").GetString());
        if (status == "invalid_path") Assert.Equal(JsonValueKind.Null, ch.GetProperty("matchesOsdSibling").ValueKind);
        if (status == "invalid_ch") Assert.Equal(OsdTools.Hash([1, 2]), ch.GetProperty("sha256").GetString());
    }

    [Fact]
    public async Task DegenerateSurfaceAndOrphanHullCannotPassAsBodies()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (image, _) = WritePair();
        // Collapse the linear part of the OSD Matrix. All four faces now map to one point.
        image.AsSpan(171, 12 * sizeof(double)).Clear();
        File.WriteAllBytes(Path.Combine(folder.FullName, "Images", "body.osd"), image);
        var report = await Audit(Pair.Replace("Images/body.osd", "empty.osd"), "AxisX1", "AxisB");
        Assert.False(report.GetProperty("complete").GetBoolean());
        var links = report.GetProperty("links");
        Assert.Equal("no_surface", links[0].GetProperty("osd").GetProperty("status").GetString());
        Assert.Equal("metadata_only", links[1].GetProperty("osd").GetProperty("status").GetString());
        Assert.False(links[1].GetProperty("referencesValid").GetBoolean());
    }

    [Fact]
    public async Task UsesCustomIdInsteadOfCaptionOrElementName()
    {
        if (!OperatingSystem.IsWindows()) return;
        WritePair();
        const string xml = """
            <Schema><SCType ID="SlideA" Caption="Main slide">
              <ImageFile DefaultValue="Images/body.osd" CHFileName="Images/body.ch"/>
            </SCType></Schema>
            """;
        var report = await Audit(xml, "SlideA", "Main slide", "SCType");
        Assert.Equal(["ok", "missing_link", "missing_link"],
            report.GetProperty("requiredBodies").EnumerateArray().Select(body => body.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task RejectsEmptyOrRepeatedRequirementsBeforeReadingFiles()
    {
        foreach (string[] ids in new string[][] { [], [" "], ["AxisB", "AxisB"], [" AxisB"], [null!] })
        {
            var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.AuditMachineFiles("", "", ids));
            Assert.Equal("MACHINE_REQUIRED_BODIES", error.Message);
        }
    }

    [Fact]
    public async Task SharesByteLimitAcrossFormatsAndDoesNotGuessSiblingNames()
    {
        if (!OperatingSystem.IsWindows()) return;
        WritePair();
        using (var stream = File.Create(Path.Combine(folder.FullName, "Images", "body.ch")))
            stream.SetLength(OsdTools.LinksByteLimit);
        var xml = """<AxisB><ImageFile DefaultValue="Images/body.osd"/></AxisB>""";
        var report = await Audit(xml, "AxisB");
        Assert.Equal("ch_required", report.GetProperty("requiredBodies")[0].GetProperty("status").GetString());
        var error = await Assert.ThrowsAsync<McpException>(() => Audit(Pair, "AxisB"));
        Assert.Equal("OSD_LINKS_BYTE_LIMIT", error.Message);
    }

    [Theory]
    [InlineData("", "", "missing")]
    [InlineData("0501", "0500", "paired")]
    [InlineData("0500", "0501", "nonstandard")]
    [InlineData("0501", "", "nonstandard")]
    [InlineData("05010500", "", "nonstandard")]
    [InlineData("0501", "050005010500", "nonstandard")]
    [InlineData("0502", "0500", "nonstandard")]
    public async Task ReportsDrawPassesIndependentlyOfFileCompleteness(string before, string after, string expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (image, _) = WritePair();
        // Keep only the fixture header, Box and Matrix. The payload is a single triangle.
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(image, 0, 299);
        writer.Write(Convert.FromHexString(before));
        writer.Write((byte)0);
        writer.Write(4);
        for (int i = 0; i < 3; i++)
        {
            writer.Write((byte)3);
            writer.Write(i == 1 ? 1f : 0f);
            writer.Write(i == 2 ? 1f : 0f);
            writer.Write(0f);
        }
        writer.Write((byte)1);
        writer.Write(Convert.FromHexString(after));
        File.WriteAllBytes(Path.Combine(folder.FullName, "Images", "body.osd"), buffer.ToArray());
        var report = await Audit(Pair, "AxisX1");
        Assert.True(report.GetProperty("complete").GetBoolean());
        var links = report.GetProperty("links");
        Assert.Equal(expected, links[0].GetProperty("osd").GetProperty("shadeWire").GetString());
        Assert.Equal(expected, links[1].GetProperty("osd").GetProperty("shadeWire").GetString());
        Assert.Equal(JsonValueKind.Null, links[2].GetProperty("osd").GetProperty("shadeWire").ValueKind);
    }

    private async Task<JsonElement> Audit(string xml, params string[] bodies)
    {
        string path = Path.Combine(folder.FullName, "machine.xml");
        File.WriteAllText(path, xml);
        string digest = OsdTools.Hash(File.ReadAllBytes(path));
        return JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest, bodies));
    }

    private (byte[] Image, byte[] Hull) WritePair()
    {
        string images = folder.CreateSubdirectory("Images").FullName;
        var image = SwissControlPair.Create(default, default).Images[0];
        File.WriteAllBytes(Path.Combine(images, "body.osd"), image);
        File.WriteAllBytes(Path.Combine(folder.FullName, "empty.osd"), image[..299]); // Box and Matrix.
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("CH stream file (version 1.00)");
        buffer.SetLength(101);
        buffer.Position = 101;
        writer.Write(1);
        writer.Write((byte)0);
        for (int vertex = 0; vertex < 4; vertex++)
        {
            writer.Write((byte)3);
            for (int axis = 1; axis <= 3; axis++) writer.Write(vertex == axis ? 1d : 0d);
        }
        foreach (var face in new[] { (0, 2, 1), (0, 1, 3), (0, 3, 2), (1, 2, 3) })
        {
            writer.Write((byte)5);
            writer.Write(face.Item1);
            writer.Write(face.Item2);
            writer.Write(face.Item3);
        }
        writer.Write((byte)2);
        byte[] hull = buffer.ToArray();
        File.WriteAllBytes(Path.Combine(images, "body.ch"), hull);
        return (image, hull);
    }

    public void Dispose() => folder.Delete(recursive: true);
}
