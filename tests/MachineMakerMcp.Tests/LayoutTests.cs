using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MachineMakerMcp.Tests;

public class LayoutTests
{
    [Fact]
    public async Task ValidatesAssignmentsByOccurrenceOverStdio()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var folder = Directory.CreateTempSubdirectory("mm-layout-");
        try
        {
            var path = Path.Combine(folder.FullName, "sample.mm.json");
            await File.WriteAllTextAsync(path, """
                {"schema":"mm.assembly/1","units":"unknown","nodes":[
                    {"id":"","parent":null,"name":"Part","model":"part.osd"},
                    {"id":"/Items/0","parent":"","name":null,"model":null},
                    {"id":"/Items/0/Items/1","parent":"/Items/0","name":"Part","model":"part.osd"}],
                 "models":[{"path":"part.osd","sha256":null,"ch":"not_requested"}],
                 "diagnostics":[{"code":"missing_osd","line":null}]}
                """);
            const string sample = """
                {"nodes":[{"id":"X","parent":"Y"},{"id":"Z","parent":"Base"},
                          {"id":"Y","parent":"Base"},{"id":"Base","parent":null}],
                 "bindings":[{"nodeId":"/Items/0/Items/1","target":"X"},{"nodeId":"","target":"Base"}]}
                """;
            const string tool = "preview_machine_layout";
            await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
            {
                Name = "Layout tests", Command = "dotnet",
                Arguments = [Environment.GetEnvironmentVariable("MM_TEST_SERVER") ?? typeof(AssemblyTools).Assembly.Location],
                WorkingDirectory = folder.FullName
            }), cancellationToken: timeout.Token);
            var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
            Assert.True(tools.Single(t => t.Name == tool).ProtocolTool.Annotations?.ReadOnlyHint);

            async Task<string> Call(JsonNode plan, string? error = null)
            {
                var response = await client.CallToolAsync(tool,
                    new Dictionary<string, object?> { ["path"] = path, ["layout"] = plan },
                    cancellationToken: timeout.Token);
                var text = response.Content.OfType<TextContentBlock>().Single().Text!;
                Assert.Equal(error != null, response.IsError == true);
                if (error != null) Assert.Contains(error, text);
                return text;
            }

            async Task Reject(string code, Action<JsonNode> edit)
            {
                var plan = JsonNode.Parse(sample)!;
                edit(plan);
                await Call(plan, code);
            }
            await Reject("LAYOUT_TREE", p => p["nodes"]![2]!["parent"] = "X");
            await Reject("LAYOUT_TREE", p => p["nodes"]![0]!["parent"] = "W");
            await Reject("LAYOUT_TREE", p => p["nodes"]![3]!["parent"] = "Y");
            await Reject("LAYOUT_TREE", p => p["nodes"]![1]!["id"] = "X");
            await Reject("LAYOUT_INCOMPLETE", p => p["bindings"]!.AsArray().RemoveAt(0));
            await Reject("LAYOUT_SOURCE", p => p["bindings"]![0]!["nodeId"] = "/Items/0");
            await Reject("LAYOUT_TARGET", p => p["bindings"]![0]!["target"] = "x");
            await Reject("LAYOUT_DUPLICATE", p => p["bindings"]![0]!["nodeId"] = "");
            await Reject("LAYOUT_FORMAT", p => p["extra"] = true);
            var input = JsonNode.Parse(sample)!;
            var result = JsonNode.Parse(await Call(input))!;
            Assert.Equal("mm.layout-preview/1", result["schema"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(input["nodes"], result["nodes"]));
            Assert.False(result["geometryChecked"]!.GetValue<bool>());
            Assert.Equal("unknown", result["units"]!.GetValue<string>());
            Assert.Equal("missing_osd", result["diagnostics"]![0]!["code"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
                [{"nodeId":"","model":"part.osd","target":"Base"},
                 {"nodeId":"/Items/0/Items/1","model":"part.osd","target":"X"}]
                """), result["assignments"]));
            Assert.Single(folder.GetFiles());
        }
        finally { folder.Delete(true); }
    }
}
