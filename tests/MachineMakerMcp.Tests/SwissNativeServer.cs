using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MachineMakerMcp.Tests;

internal sealed class SwissNativeFactAttribute : FactAttribute
{
    public SwissNativeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MM_TEST_SWISS_NATIVE") != "1")
            Skip = "Set MM_TEST_SWISS_NATIVE=1, MM19_HOME and MM_CAM_EXE to test installed MachineCore.";
    }
}

internal static class SwissNativeServer
{
    internal delegate Task<JsonNode> CallTool(string name, JsonNode args);

    internal static async Task Run(Func<CallTool, Task> test)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var folder = Directory.CreateTempSubdirectory("mm-native-swiss-");
        try
        {
            await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
            {
                Name = "Swiss native", Command = "dotnet", Arguments = [typeof(OsdTools).Assembly.Location],
                WorkingDirectory = folder.FullName,
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["TEMP"] = folder.FullName, ["TMP"] = folder.FullName, ["TMPDIR"] = folder.FullName
                }
            }), cancellationToken: token);

            async Task<JsonNode> Call(string name, JsonNode args)
            {
                var response = await client.CallToolAsync(name, args.Deserialize<Dictionary<string, object?>>()!,
                    cancellationToken: token);
                string body = Assert.Single(response.Content.OfType<TextContentBlock>()).Text!;
                Assert.False(response.IsError == true, body);
                return JsonNode.Parse(body)!;
            }

            await test(Call);
        }
        finally { folder.Delete(true); }
    }
}
