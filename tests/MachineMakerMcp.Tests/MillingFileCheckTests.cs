using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class MillingFileCheckTests : IDisposable
{
    private const string Xml = "MM_0123456789abcdef0123456789abcdef.xml";
    private const string Image = "Images/X.osd";
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-compare-");
    private readonly JsonElement inventory;

    public MillingFileCheckTests()
    {
        folder.CreateSubdirectory("Images");
        object Save(string path, byte[] bytes)
        {
            File.WriteAllBytes(Path.Combine(folder.FullName, path), bytes);
            return new { path, size = bytes.Length, sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
        }
        inventory = JsonSerializer.SerializeToElement(new
        {
            schema = MillingInventory.Version,
            files = new[] { Save(Image, new byte[236]), Save(Xml, "opaque"u8.ToArray()) }
        });
    }

    public void Dispose() => folder.Delete(true);

    private Task<MillingFileCheck.Result> Compare() =>
        MillingFileCheck.Compare(folder.FullName, inventory, default);

    [Fact]
    public async Task ChecksBytesNotXmlAndReportsThreeDifferencesTogether()
    {
        Assert.True((await Compare()).Matches);
        File.Delete(Path.Combine(folder.FullName, Xml));
        var data = new byte[236];
        data[^1] = 1;
        File.WriteAllBytes(Path.Combine(folder.FullName, Image), data);
        File.WriteAllBytes(Path.Combine(folder.FullName, "z.txt"), []);
        File.WriteAllBytes(Path.Combine(folder.FullName, "Images/Extra.osd"), []);
        var result = await Compare();
        Assert.False(result.Matches);
        Assert.Equal([Xml], result.Missing);
        Assert.Equal([Image], result.Changed);
        Assert.Equal(["Images/Extra.osd", "z.txt"], result.Extra);
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(folder.FullName, Image)));
    }

    [Fact]
    public async Task SkipsContentOfExtrasAndWrongSizes()
    {
        using var extra = File.Create(Path.Combine(folder.FullName, "extra.txt"));
        using var empty = File.Create(Path.Combine(folder.FullName, Image));
        var result = await Compare();
        Assert.Equal([Image], result.Changed);
        Assert.Equal(["extra.txt"], result.Extra);
        Assert.False(result.Matches);
    }

    [Fact]
    public async Task AbsentImagesDirectoryAndCaseChangeAreReported()
    {
        folder.GetDirectories().Single().Delete(true);
        var lower = Xml.ToLowerInvariant();
        var original = Path.Combine(folder.FullName, Xml);
        File.Delete(original);
        File.WriteAllBytes(Path.Combine(folder.FullName, lower), "opaque"u8.ToArray());
        var result = await Compare();
        Assert.Equal([Image, Xml], result.Missing);
        Assert.Equal([lower], result.Extra);
        Assert.Empty(result.Changed);
    }

    [Fact]
    public async Task RejectsUnknownDirectoriesAndExcessiveFileCount()
    {
        var unknown = folder.CreateSubdirectory("unexpected");
        Assert.Equal("FILES_UNSAFE_PATH", (await Assert.ThrowsAsync<McpException>(Compare)).Message);
        unknown.Delete();
        for (int i = 0; i < 254; i++) File.WriteAllBytes(Path.Combine(folder.FullName, $"{i}.txt"), []);
        Assert.Equal(254, (await Compare()).Extra.Length);
        File.WriteAllBytes(Path.Combine(folder.FullName, "last.txt"), []);
        Assert.Equal("FILES_LIMIT", (await Assert.ThrowsAsync<McpException>(Compare)).Message);
    }

    [Fact]
    public async Task RefusesUnsafePathsAndCancellation()
    {
        foreach (var path in new[] { ".", @"C:\", @"\\host\share", @"\\?\C:\draft", folder.FullName + "/../sub",
                                     "C:/COM1", "C:/draft:stream", "C:/draft./sub" })
            Assert.Equal("FILES_UNSAFE_PATH", (await Assert.ThrowsAsync<McpException>(() =>
                MillingFileCheck.Compare(path, inventory, default))).Message);
        foreach (var key in new[] { "../X.osd", @"Images\X.osd", "Images/Y.osd:other", "Images//X.osd",
                                    "C:/a.xml", "other.xml", "Images/x.osd", "Images/CON.osd" })
        {
            var json = JsonNode.Parse(inventory.GetRawText())!;
            json["files"]![0]!["path"] = key;
            Assert.Equal("FILES_UNSAFE_PATH", Assert.Throws<McpException>(() =>
                MillingFileCheck.Parse(JsonSerializer.SerializeToElement(json))).Message);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MillingFileCheck.Compare(folder.FullName, inventory, new CancellationToken(true)));
    }

    [Fact]
    public async Task InvalidInventoryBeforeDirectoryAccess()
    {
        var raw = inventory.GetRawText();
        var row = inventory.GetProperty("files")[0].GetRawText();
        foreach (var invalid in new[]
        {
            "{}", "null", raw.Replace("\"files\":", "\"files\":null,\"files\":"),
            raw.Replace("\"size\":236", "\"size\":1,\"size\":236"), raw.Replace("\"size\":236", "\"size\":true"),
            raw.Replace("\"size\":236", "\"size\":236.0"), raw.Replace("\"size\":236", "\"size\":0"),
            raw.Replace("\"size\":236", $"\"size\":{MillingInventory.ImageLimit + 1}"),
            raw.Replace("\"path\":", "\"other\":2,\"path\":"),
            raw.Replace("\"files\":", "\"extra\":0,\"files\":"), raw.Replace(row, "null"),
            raw.Replace(row, row + "," + row), raw.Replace("\"sha256\":", "\"sha256\":null,\"wrong\":"),
            raw.Replace("\"files\":", new string(' ', 65536) + "\"files\":")
        })
        {
            var doc = JsonSerializer.Deserialize<JsonElement>(invalid);
            Assert.Equal("FILES_FORMAT", (await Assert.ThrowsAsync<McpException>(() =>
                MillingFileCheck.Compare("bad", doc, default))).Message);
        }
    }
}
