using System.Buffers.Binary;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class OsdLinksTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-osd-links-");

    [Fact]
    public async Task ReportsEveryReferenceAndCountsPathsAndPayloads()
    {
        Directory.CreateDirectory(Path.Combine(folder.FullName, "Images"));
        byte[] empty = EmptyOsd(0);
        Write("Images/axis.osd", empty);
        Write("Images/moved.osd", EmptyOsd(10));
        byte[] bad = [1, 2, 3];
        Write("Images/bad.osd", bad);
        string path = Schema("""
            <Machine ID="M" xmlns="urn:machine">
              <Schema><Node ID="X"><ImageFile DefaultValue="Images\axis.osd"/>
                <Node ID="Y"><ImageFile DefaultValue="Images/axis.osd"/></Node>
                <Node ID="Z"><ImageFile>Images/moved.osd</ImageFile></Node>
                <ImageFile DefaultValue="Images/missing.osd"/>
                <ImageFile DefaultValue="Images/bad.osd"/>
                <ImageFile DefaultValue=""/>
              </Node></Schema>
            </Machine>
            """);
        using var report = JsonDocument.Parse(await Inspect(path));
        JsonElement result = report.RootElement;
        Assert.Equal("mm.osd-links/1", result.GetProperty("schema").GetString());
        Assert.False(result.GetProperty("branchActivityChecked").GetBoolean());
        Assert.False(result.GetProperty("posesChecked").GetBoolean());
        Assert.Equal(6, result.GetProperty("linkCount").GetInt32());
        Assert.Equal(2 * empty.Length + bad.Length, result.GetProperty("uniqueBytes").GetInt32());
        JsonElement[] links = result.GetProperty("links").EnumerateArray().ToArray();
        Assert.Equal(new[] { "M", "X", "Y" }, links[1].GetProperty("nodePath").EnumerateArray()
            .Select(value => value.GetString()));
        Assert.Equal(new[] { "metadata_only", "metadata_only", "metadata_only", "missing", "invalid_osd", "unassigned" },
            links.Select(link => link.GetProperty("status").GetString()));
        Assert.Equal(new[] { 2, 2, 1, 1, 1, 0 }, links.Select(link => link.GetProperty("pathReferenceCount").GetInt32()));
        Assert.Equal(new[] { 3, 3, 3, 0, 0, 0 }, links.Select(link => link.GetProperty("payloadReferenceCount").GetInt32()));
        Assert.True(links[0].GetProperty("metadataOnly").GetBoolean());
        Assert.Equal(OsdTools.Hash(empty), links[0].GetProperty("sha256").GetString());
        Assert.Equal(OsdTools.Hash(bad), links[4].GetProperty("sha256").GetString());
        Assert.NotEqual(links[0].GetProperty("sha256").GetString(), links[2].GetProperty("sha256").GetString());
        Assert.Equal(links[0].GetProperty("payloadSha256").GetString(), links[2].GetProperty("payloadSha256").GetString());
    }

    [Theory]
    [InlineData(@"..\escape.osd")]
    [InlineData("Images/../escape.osd")]
    [InlineData("/absolute.osd")]
    [InlineData(@"C:\absolute.osd")]
    [InlineData(@"\\server\share\file.osd")]
    [InlineData("Images/file.txt:stream.osd")]
    [InlineData("Images/./file.osd")]
    [InlineData("Images//file.osd")]
    [InlineData("Images/aux.osd")]
    public async Task RejectsUnsafeReference(string reference)
    {
        string path = Schema($"""<Machine><ImageFile DefaultValue="{reference}"/></Machine>""");
        using var report = JsonDocument.Parse(await Inspect(path));
        Assert.Equal(0, report.RootElement.GetProperty("uniqueBytes").GetInt32());
        Assert.Equal("invalid_path", report.RootElement.GetProperty("links")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task RefusesDtdExcessiveDepthAndTooManyReferences()
    {
        string dtd = Schema("""<!DOCTYPE root [<!ENTITY x SYSTEM "file:///C:/never-open.osd">]><root><ImageFile>&x;</ImageFile></root>""");
        await ExpectError(dtd, "OSD_LINKS_XML_INVALID");

        string deep = Schema(string.Concat(Enumerable.Repeat("<a>", 65)) + string.Concat(Enumerable.Repeat("</a>", 65)));
        await ExpectError(deep, "OSD_LINKS_XML_DEPTH");

        string many = Schema("<root>" + string.Concat(Enumerable.Repeat("<ImageFile/>", 513)) + "</root>");
        await ExpectError(many, "OSD_LINKS_COUNT_LIMIT");
    }

    [Fact]
    public async Task EnforcesXmlSizeAndTotalBytesBeforeReadingLargeFiles()
    {
        string xml = Path.Combine(folder.FullName, "large.xml");
        using (var stream = File.Create(xml)) stream.SetLength(4 * 1024 * 1024 + 1);
        await ExpectError(xml, "OSD_TOO_LARGE");

        foreach (string name in new[] { "a.osd", "b.osd" })
        {
            using var stream = File.Create(Path.Combine(folder.FullName, name));
            stream.SetLength(OsdTools.LinksByteLimit / 2 + 1);
        }
        await ExpectError(Schema("""
            <root><ImageFile DefaultValue="a.osd"/><ImageFile DefaultValue="b.osd"/></root>
            """), "OSD_LINKS_BYTE_LIMIT");
    }

    private static byte[] EmptyOsd(double x)
    {
        byte[] bytes = new byte[236];
        "+ The CAM: OpenGL stream file (version 2.00)"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(101), 2);
        bytes[105] = 7;
        for (int i = 0; i < 16; i += 5)
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(106 + i * 8), 1);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(106 + 12 * 8), x);
        bytes[234] = 5;
        return bytes;
    }

    private async Task ExpectError(string path, string code)
    {
        var error = await Assert.ThrowsAsync<McpException>(() => Inspect(path));
        Assert.Equal(code, error.Message);
    }

    private static async Task<string> Inspect(string path) =>
        await OsdTools.InspectLinks(path, OsdTools.Hash(await File.ReadAllBytesAsync(path)));

    private string Schema(string content)
    {
        string path = Path.Combine(folder.FullName, "machine.xml");
        File.WriteAllText(path, content);
        return path;
    }

    private void Write(string relative, byte[] bytes) => File.WriteAllBytes(Path.Combine(folder.FullName, relative), bytes);

    public void Dispose() => folder.Delete(recursive: true);
}
