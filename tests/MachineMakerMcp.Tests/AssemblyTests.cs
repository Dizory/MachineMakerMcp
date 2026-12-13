using System.Text.Json;
using System.Security.Cryptography;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class AssemblyTests : IDisposable
{
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-exchange-");

    async Task<JsonElement> Run(object data)
    {
        var path = Path.Combine(folder.FullName, "assembly.mm.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(data));
        var json = await AssemblyTools.InspectAssembly(path, default);
        return JsonSerializer.Deserialize<JsonElement>(json);
    }

    static object Sample(string path = "part.osd", string? hash = null, string schema = "mm.assembly/1",
                         string id = "/Items/0", string parent = "") => new
    {
        schema, units = "unknown",
        nodes = new object[]
        {
            new { id = "", parent = (string?)null, name = "Base", model = (string?)null },
            new { id, parent, name = "Head", model = path }
        },
        models = new[] { new { path, sha256 = hash, ch = "not_requested" } },
        diagnostics = Array.Empty<object>()
    };

    [Theory]
    [InlineData("../part.osd")]
    [InlineData("/part.osd")]
    [InlineData("C:/models/part.osd")]
    [InlineData(@"sub\part.osd")]
    [InlineData("part.osd:extra.osd")]
    [InlineData("part.json")]
    [InlineData("folder/NUL.osd")]
    public async Task RejectsInvalidReferences(string path)
    {
        var ex = await Assert.ThrowsAsync<McpException>(() => Run(Sample(path)));
        Assert.Equal("ASSEMBLY_MODEL", ex.Message);
    }

    [Fact]
    public async Task RequiresKnownVersionAndTree()
    {
        await Assert.ThrowsAsync<McpException>(() => Run(Sample(schema: "mm.assembly/2")));
        await Assert.ThrowsAsync<McpException>(() => Run(Sample(id: "/Items/0/Items/1")));
        await Assert.ThrowsAsync<McpException>(() => Run(Sample(parent: "/Items/3")));
        await Assert.ThrowsAsync<McpException>(() => Run(Sample(id: "")));
    }

    [Fact]
    public async Task DetectsChangeAndMissingModelsBeforeLoadingMachineCore()
    {
        var missing = await Run(Sample());
        Assert.False(missing.GetProperty("complete").GetBoolean());
        Assert.Equal("MISSING_AT_EXPORT", Status(missing));
        var path = Path.Combine(folder.FullName, "part.osd");
        var data = new byte[106];
        var hash = Convert.ToHexStringLower(SHA256.HashData(data));
        Assert.Equal("FILE_NOT_FOUND", Status(await Run(Sample(hash: hash))));
        await File.WriteAllBytesAsync(path, data);
        Assert.Equal("OSD_INVALID", Status(await Run(Sample(hash: hash))));
        data[105] = 1;
        await File.WriteAllBytesAsync(path, data);
        Assert.Equal("OSD_DIGEST_MISMATCH", Status(await Run(Sample(hash: hash))));
    }

    static string? Status(JsonElement response) =>
        response.GetProperty("models")[0].GetProperty("status").GetString();

    public void Dispose() => folder.Delete(true);
}
