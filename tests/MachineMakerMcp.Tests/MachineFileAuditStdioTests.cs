using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MachineMakerMcp.Tests;

public class MachineFileAuditStdioTests
{
    [Fact]
    public async Task ValidatesSourceAndReportsMissingMachineFilesOverStdio()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var folder = Directory.CreateTempSubdirectory("mm-machine-files-");
        try
        {
            const string toolName = "audit_machine_files";
            const string xml = """
                <Schema><AxisX1><ImageFile DefaultValue="missing.osd" CHFileName="missing.ch"/></AxisX1></Schema>
                """;
            var path = Path.Combine(folder.FullName, "machine.xml");
            await File.WriteAllTextAsync(path, xml, token);
            var server = Environment.GetEnvironmentVariable("MM_TEST_SERVER") ?? typeof(OsdTools).Assembly.Location;
            await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
            {
                Name = "Machine file audit tests", Command = "dotnet", Arguments = [server],
                WorkingDirectory = folder.FullName
            }), cancellationToken: token);
            var tools = await client.ListToolsAsync(cancellationToken: token);
            var tool = Assert.Single(tools, item => item.Name == toolName).ProtocolTool;
            Assert.True(tool.Annotations?.ReadOnlyHint);
            Assert.Contains(tool.InputSchema.GetProperty("required").EnumerateArray(),
                property => property.GetString() == "requiredBodies");
            Assert.DoesNotContain(tool.InputSchema.GetProperty("required").EnumerateArray(),
                property => property.GetString() == "expectedImages");
            Assert.True(tool.InputSchema.GetProperty("properties").TryGetProperty("expectedImages", out _));

            async Task<JsonElement> Call(string digest, string? error = null)
            {
                var response = await client.CallToolAsync(toolName, new Dictionary<string, object?>
                {
                    ["path"] = path, ["sourceSha256"] = digest, ["requiredBodies"] = new[] { "AxisX1", "AxisB" }
                }, cancellationToken: token);
                var body = Assert.Single(response.Content.OfType<TextContentBlock>()).Text!;
                Assert.True((response.IsError == true) == (error != null), body);
                if (error is null) return JsonSerializer.Deserialize<JsonElement>(body);
                Assert.Contains(error, body);
                return default;
            }

            await Call(new string('0', 64), "OSD_DIGEST_MISMATCH");
            var digest = OsdTools.Hash(await File.ReadAllBytesAsync(path, token));
            var report = await Call(digest);
            Assert.Equal("mm.machine-files/1", report.GetProperty("schema").GetString());
            Assert.False(report.GetProperty("complete").GetBoolean());
            var link = Assert.Single(report.GetProperty("links").EnumerateArray());
            Assert.Equal("missing", link.GetProperty("osd").GetProperty("status").GetString());
            Assert.Equal("missing", link.GetProperty("ch").GetProperty("status").GetString());
            Assert.Equal("missing_link", report.GetProperty("requiredBodies")[1].GetProperty("status").GetString());

            await File.WriteAllTextAsync(path, xml.Replace("AxisX1", "AxisB", StringComparison.Ordinal), token);
            await Call(digest, "OSD_DIGEST_MISMATCH");
            var refreshed = await Call(OsdTools.Hash(await File.ReadAllBytesAsync(path, token)));
            Assert.Equal("missing_link", refreshed.GetProperty("requiredBodies")[0].GetProperty("status").GetString());
        }
        finally { folder.Delete(true); }
    }
}
