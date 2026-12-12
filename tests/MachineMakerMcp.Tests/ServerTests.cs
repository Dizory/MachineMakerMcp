using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Text.Json;

namespace MachineMakerMcp.Tests;

public class ServerTests
{
    [Fact]
    public async Task RejectsTruncatedRecordsBeforeLoadingMachineCore()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.osd");
        try
        {
            var bytes = new byte[106];
            "OpenGL stream file (version 2.00)"u8.CopyTo(bytes);
            bytes[105] = 7;
            await File.WriteAllBytesAsync(path, bytes);
            await Assert.ThrowsAsync<InvalidDataException>(() => MachineTools.Inspect(path, default));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task RunsAcrossStdio()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var entry = Environment.GetEnvironmentVariable("MM_TEST_SERVER") ?? typeof(MachineTools).Assembly.Location;
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Name = "MachineMaker tests", Command = "dotnet", Arguments = [entry]
        }), cancellationToken: timeout.Token);
        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.Contains(tools, t => t.Name == "machine_status");
        Assert.Contains(tools, t => t.Name == "inspect_osd");
        var status = await client.CallToolAsync("machine_status", cancellationToken: timeout.Token);
        var info = JsonDocument.Parse(status.Content.OfType<TextContentBlock>().Single().Text!).RootElement;
        Assert.Equal(MachineTools.Version, info.GetProperty("version").GetString());
        var invalid = await client.CallToolAsync("inspect_osd",
            new Dictionary<string,object?> { ["path"] = "invalid.txt" }, cancellationToken: timeout.Token);
        Assert.True(invalid.IsError);
        var sample = Environment.GetEnvironmentVariable("MM_TEST_OSD");
        if (sample is null) return;
        Assert.True(info.GetProperty("readerAvailable").GetBoolean());
        var result = await client.CallToolAsync("inspect_osd",
            new Dictionary<string,object?> { ["path"] = sample }, cancellationToken: timeout.Token);
        var text = result.Content.OfType<TextContentBlock>().Single().Text!;
        Assert.True(result.IsError != true, text);
        var mesh = JsonDocument.Parse(text).RootElement;
        Assert.Equal(2, mesh.GetProperty("version").GetInt32());
        Assert.True(mesh.GetProperty("vertices").GetInt32() > 0);
        Assert.Equal(16, mesh.GetProperty("matrixRowMajor").GetArrayLength());
        if (Path.GetFileName(sample) == "LowerEDMHead.osd")
            Assert.Equal(844, mesh.GetProperty("vertices").GetInt32());
    }
}
