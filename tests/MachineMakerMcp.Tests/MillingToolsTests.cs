using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MachineMakerMcp.Tests;

public class MillingToolsTests
{
    [Fact]
    public async Task CancelledDraftDoesNotStartWorker()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MillingTools.CreateMillingDraft("", default, default, new CancellationToken(true)));
    }

    [Fact]
    public async Task DraftRequiresCamConfigurationAndDoesNotAcceptOutputPath()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Name = "Draft configuration test",
            Command = "dotnet",
            Arguments = [Environment.GetEnvironmentVariable("MM_TEST_SERVER") ?? typeof(MillingTools).Assembly.Location],
            EnvironmentVariables = new Dictionary<string, string?> { ["MM_CAM_EXE"] = "" }
        }), cancellationToken: limit.Token);
        var tools = await client.ListToolsAsync(cancellationToken: limit.Token);
        var tool = tools.Single(t => t.Name == "create_milling_draft").ProtocolTool;
        Assert.False(tool.Annotations?.ReadOnlyHint);
        Assert.False(tool.Annotations?.DestructiveHint);
        Assert.False(tool.Annotations?.IdempotentHint);
        Assert.Equal(["layout", "path", "poses"],
            tool.InputSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order().ToArray());
        var empty = JsonSerializer.SerializeToElement(new { });
        var result = await client.CallToolAsync(tool.Name,
            new Dictionary<string, object?> { ["path"] = "case.mm.json", ["layout"] = empty, ["poses"] = empty },
            cancellationToken: limit.Token);
        Assert.True(result.IsError);
        Assert.Contains("CAM_PATH_REQUIRED", result.Content.OfType<TextContentBlock>().Single().Text);
        Assert.Contains(await client.ListToolsAsync(cancellationToken: limit.Token), t => t.Name == tool.Name);
    }
}
