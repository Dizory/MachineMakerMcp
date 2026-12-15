using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Text.Json;

namespace MachineMakerMcp.Tests;

public class ServerTests
{
    // Same record layout as Mira2/Images/AxisY.osd, without the vendor model.
    internal static byte[] EmptyOsd()
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("+ The CAM: OpenGL stream file (version 2.00)"u8);
        buffer.Position = 101;
        writer.Write(2);
        writer.Write((byte)6); // Box
        writer.Write(new byte[64]);
        writer.Write((byte)7); // Matrix
        for (int i = 0; i < 16; ++i) writer.Write(i % 5 == 0 ? 1.0 : 0.0);
        writer.Write(new byte[] { 5, 1, 5, 0 }); // ShadeWireMode
        return buffer.ToArray();
    }

    [Fact]
    public async Task RejectsIncompleteOrInvalidStreamsEvenAfterMetadata()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.osd");
        try
        {
            var empty = EmptyOsd();
            var wrongVersion = (byte[])empty.Clone();
            wrongVersion[101] = 1;
            byte[][] invalid =
            [
                wrongVersion,                 // Not a v2 stream
                empty[..105],                 // Header only
                empty[..^1],                  // Truncated ShadeWireMode
                [.. empty, 0, 4, 0, 0, 0],   // Begin without End
                [.. empty, 3, .. new byte[12]], // Vertex outside a primitive
                [.. empty, 255]               // Unknown record
            ];
            foreach (var bytes in invalid)
            {
                await File.WriteAllBytesAsync(path, bytes);
                await Assert.ThrowsAsync<InvalidDataException>(() => MachineTools.Inspect(path, default));
            }
        }
        finally { File.Delete(path); }
    }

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
        Assert.Contains(tools, t => t.Name == "inspect_assembly");
        var empty = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.osd");
        try
        {
            await File.WriteAllBytesAsync(empty, EmptyOsd());
            var diagnostic = await client.CallToolAsync("inspect_osd",
                new Dictionary<string, object?> { ["path"] = empty }, cancellationToken: timeout.Token);
            Assert.True(diagnostic.IsError);
            Assert.Contains("OSD_NO_PRIMITIVES", diagnostic.Content.OfType<TextContentBlock>().Single().Text);
            await File.WriteAllBytesAsync(empty, EmptyOsd()[..^1]);
            var broken = await client.CallToolAsync("inspect_osd",
                new Dictionary<string, object?> { ["path"] = empty }, cancellationToken: timeout.Token);
            Assert.True(broken.IsError);
            Assert.DoesNotContain("OSD_NO_PRIMITIVES", broken.Content.OfType<TextContentBlock>().Single().Text);
        }
        finally { File.Delete(empty); }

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
