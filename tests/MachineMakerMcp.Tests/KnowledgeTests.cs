using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MachineMakerMcp.Tests;

public class KnowledgeTests
{
    const string Commit = "81535d455b20fa839ee65c6b85d9294a1b62b366";
    const string Id = "osd.no_primitives";

    [Fact]
    public void EmbeddedFileMatchesApprovedBytesAndHasAttribution()
    {
        using var stream = typeof(KnowledgeTools).Assembly.GetManifestResourceStream("knowledge.osd.no_primitives.json");
        Assert.NotNull(stream);
        Assert.Equal("49bfba0a1b590cc2e35d73b911290728c6fe97574c015d62871f0bd083ca3894",
                     Convert.ToHexStringLower(SHA256.HashData(stream)));
        var notice = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "knowledge", "NOTICE.md"));
        Assert.Contains("Автор — anzory", notice);
        Assert.Contains("Редакция — 1", notice);
        Assert.Contains($"https://github.com/anzory/MachineMaker19-Research/blob/{Commit}/knowledge/topics/{Id}.json", notice);
    }

    [Fact]
    public async Task FindsDiagnosticOfflineAndRecoversAfterUnknownId()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var entry = Environment.GetEnvironmentVariable("MM_TEST_SERVER") ?? typeof(MachineTools).Assembly.Location;
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Name = "Knowledge tests", Command = "dotnet", Arguments = [entry],
            WorkingDirectory = Path.GetTempPath()
        }), cancellationToken: timeout.Token);
        Assert.Contains("mm_knowledge_list", client.ServerInstructions);
        Assert.Contains("mm_knowledge(id)", client.ServerInstructions);
        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.Contains(Id, tools.Single(x => x.Name == "inspect_osd").Description);
        foreach (var name in new[] { "mm_knowledge_list", "mm_knowledge" })
            Assert.True(tools.Single(x => x.Name == name).ProtocolTool.Annotations?.ReadOnlyHint);

        async Task<string> Call(string name, string? id = null, bool error = false)
        {
            var result = await client.CallToolAsync(name,
                id == null ? null : new Dictionary<string, object?> { ["id"] = id },
                cancellationToken: timeout.Token);
            var text = result.Content.OfType<TextContentBlock>().Single().Text!;
            Assert.Equal(error, result.IsError == true);
            return text;
        }

        var list = JsonSerializer.Deserialize<JsonElement>(await Call("mm_knowledge_list"));
        Assert.Equal(Commit, list.GetProperty("sourceCommit").GetString());
        var summary = Assert.Single(list.GetProperty("topics").EnumerateArray());
        Assert.Equal(4, summary.EnumerateObject().Count());
        Assert.Equal(1, summary.GetProperty("revision").GetInt32());
        Assert.Contains(summary.GetProperty("codes").EnumerateArray(),
                        code => code.GetString() == "OSD_NO_PRIMITIVES");
        Assert.Equal(Id, summary.GetProperty("id").GetString());
        foreach (var unknown in new[] { "OSD.NO_PRIMITIVES", "../knowledge/NOTICE.md" })
            Assert.Contains(unknown, await Call("mm_knowledge", unknown, true));

        var full = JsonSerializer.Deserialize<JsonElement>(await Call("mm_knowledge", summary.GetProperty("id").GetString()));
        Assert.Equal(Commit, full.GetProperty("sourceCommit").GetString());
        var topic = full.GetProperty("topic");
        foreach (var key in new[] { "id", "revision", "title", "codes" })
            Assert.True(JsonElement.DeepEquals(summary.GetProperty(key), topic.GetProperty(key)));
        using var stream = typeof(KnowledgeTools).Assembly.GetManifestResourceStream("knowledge.osd.no_primitives.json")!;
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(stream), topic));
    }
}
