using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MachineMakerMcp.Tests;

public class LayoutTests
{
    [Theory]
    [InlineData(401.75, 1.75)]
    [InlineData(0, -400)]
    [InlineData(-400, -800)]
    public async Task ConvertsBaseFrameOnlyForZByTarget(double inputZ, double localZ)
    {
        var folder = Directory.CreateTempSubdirectory("mm-base-");
        try
        {
            var path = Path.Combine(folder.FullName, "sample.mm.json");
            await File.WriteAllTextAsync(path, """
                {"schema":"mm.assembly/1","units":"mm","nodes":[
                    {"id":"","parent":null,"name":null,"model":"part.osd"},
                    {"id":"/Items/0","parent":"","name":null,"model":"part.osd"}],
                 "models":[{"path":"part.osd","sha256":null,"ch":"not_requested"}],
                 "diagnostics":[{"code":"missing_osd","line":null}]}
                """);
            var layout = JsonSerializer.Deserialize<JsonElement>("""
                {"nodes":[{"id":"Z","parent":"Base"},{"id":"X","parent":"Y"},
                          {"id":"Y","parent":"Base"},{"id":"Base","parent":null}],
                 "bindings":[{"nodeId":"/Items/0","target":"Y"},{"nodeId":"","target":"Z"}]}
                """);
            double[] matrix = [0,0,1,10.125, 1,0,0,-4.25, 0,1,0,inputZ, 0,0,0,1];
            var input = JsonSerializer.SerializeToElement(new
            {
                frame = "Base", units = "mm",
                placements = new[] { "/Items/0", "" }.Select(nodeId => new { nodeId, matrixRowMajor = matrix })
            });
            var report = JsonSerializer.Deserialize<JsonElement>(
                await AssemblyTools.LocalizeMillingPoses(path, layout, input, default));
            Assert.Equal("missing_osd", report.GetProperty("diagnostics")[0].GetProperty("code").GetString());
            var poses = report.GetProperty("poses");
            var preview = JsonSerializer.Deserialize<JsonElement>(
                await AssemblyTools.PreviewMachinePlacements(path, layout, poses, default));
            var rows = preview.GetProperty("assignments");
            Assert.Equal("Z", rows[0].GetProperty("target").GetString());
            Assert.Equal(matrix, rows[1].GetProperty("matrixRowMajor").Deserialize<double[]>());
            matrix[11] = localZ;
            Assert.Equal(matrix, rows[0].GetProperty("matrixRowMajor").Deserialize<double[]>());
            var error = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(
                () => AssemblyTools.LocalizeMillingPoses(path, layout, poses, default));
            Assert.Equal("POSE_FORMAT", error.Message);
            Assert.Single(folder.GetFiles());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task PlacesRepeatedMeshByOccurrenceIncludingRoot()
    {
        var folder = Directory.CreateTempSubdirectory("mm-poses-");
        try
        {
            var path = Path.Combine(folder.FullName, "poses.mm.json");
            await File.WriteAllTextAsync(path, """
                {"schema":"mm.assembly/1","units":"mm","nodes":[
                    {"id":"","parent":null,"name":null,"model":"part.osd"},
                    {"id":"/Items/0","parent":"","name":null,"model":"part.osd"}],
                 "models":[{"path":"part.osd","sha256":null,"ch":"not_requested"}],"diagnostics":[]}
                """);
            var layout = JsonSerializer.Deserialize<JsonElement>("""
                {"nodes":[{"id":"Base","parent":null},{"id":"Y","parent":"Base"},
                          {"id":"X","parent":"Y"},{"id":"Z","parent":"Base"}],
                 "bindings":[{"nodeId":"/Items/0","target":"X"},{"nodeId":"","target":"Base"}]}
                """);
            var poses = JsonNode.Parse("""
                {"units":"mm","placements":[
                    {"nodeId":"/Items/0","matrixRowMajor":[0,-1,0,5,1,0,0,6,0,0,1,7,0,0,0,1]},
                    {"nodeId":"","matrixRowMajor":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]}]}
                """)!;
            Task<string> Preview() => AssemblyTools.PreviewMachinePlacements(
                path, layout, JsonSerializer.SerializeToElement(poses), default);
            var rows = JsonNode.Parse(await Preview())!["assignments"]!;
            Assert.Equal("", rows[0]!["nodeId"]!.GetValue<string>());
            Assert.Equal("X", rows[1]!["target"]!.GetValue<string>());
            for (int i = 0; i < 2; i++)
                Assert.True(JsonNode.DeepEquals(poses["placements"]![1 - i]!["matrixRowMajor"],
                                                rows[i]!["matrixRowMajor"]));
            poses["placements"]![0]!["matrixRowMajor"]![1] = 1;
            var error = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(Preview);
            Assert.Equal("POSE_MATRIX", error.Message);
            Assert.Single(folder.GetFiles());
        }
        finally { folder.Delete(true); }
    }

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
            const string inspect = "inspect_machine_layout";
            await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
            {
                Name = "Layout tests", Command = "dotnet",
                Arguments = [Environment.GetEnvironmentVariable("MM_TEST_SERVER") ?? typeof(AssemblyTools).Assembly.Location],
                WorkingDirectory = folder.FullName
            }), cancellationToken: timeout.Token);
            var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
            Assert.True(tools.Single(t => t.Name == tool).ProtocolTool.Annotations?.ReadOnlyHint);
            Assert.True(tools.Single(t => t.Name == inspect).ProtocolTool.Annotations?.ReadOnlyHint);

            async Task<string> Call(JsonNode plan, string? error = null, string name = tool)
            {
                var response = await client.CallToolAsync(name,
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
                await Call(plan, code, inspect);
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
            var report = JsonNode.Parse(await Call(input, name: inspect))!;
            Assert.Equal("mm.layout-inspection/1", report["schema"]!.GetValue<string>());
            foreach (var field in new[] { "geometryChecked", "assemblyComplete", "millimetresDeclared",
                                          "chChecked", "kinematicsChecked" })
                Assert.False(report[field]!.GetValue<bool>());
            Assert.Single(report["models"]!.AsArray());
            Assert.True(JsonNode.DeepEquals(result["diagnostics"], report["diagnostics"]));
            foreach (var assignment in result["assignments"]!.AsArray())
                assignment!["status"] = "MISSING_AT_EXPORT";
            Assert.True(JsonNode.DeepEquals(result["assignments"], report["assignments"]));
            Assert.Single(folder.GetFiles());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task MapsDigestFailuresAndMissingModelsToAffectedAssignments()
    {
        var folder = Directory.CreateTempSubdirectory("mm-layout-digest-");
        try
        {
            var path = Path.Combine(folder.FullName, "case.mm.json");
            var bytes = new byte[106];
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            bytes[105] = 1;
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "part.osd"), bytes);
            await File.WriteAllTextAsync(path, $$"""
                {"schema":"mm.assembly/1","units":"mm","nodes":[
                    {"id":"","parent":null,"name":"Part","model":"part.osd"},
                    {"id":"/Items/0","parent":"","name":null,"model":"other.osd"},
                    {"id":"/Items/1","parent":"","name":"Part","model":"part.osd"}],
                 "models":[{"path":"other.osd","sha256":"{{hash}}","ch":"ok"},
                           {"path":"part.osd","sha256":"{{hash}}","ch":"not_requested"}],
                 "diagnostics":[]}
                """);
            var layout = JsonSerializer.Deserialize<JsonElement>("""
                {"nodes":[{"id":"Base","parent":null},{"id":"X","parent":"Base"},
                          {"id":"Y","parent":"X"},{"id":"Z","parent":"Y"}],
                 "bindings":[{"nodeId":"/Items/1","target":"Z"},{"nodeId":"/Items/0","target":"Y"},
                             {"nodeId":"","target":"X"}]}
                """);
            var report = JsonNode.Parse(await AssemblyTools.InspectMachineLayout(path, layout, default))!;
            var old = JsonNode.Parse(await AssemblyTools.InspectAssembly(path, default))!;
            Assert.True(JsonNode.DeepEquals(old["models"], report["models"]));
            Assert.True(report["millimetresDeclared"]!.GetValue<bool>());
            Assert.False(report["geometryChecked"]!.GetValue<bool>());
            Assert.False(report["assemblyComplete"]!.GetValue<bool>());
            Assert.Equal(new[] { "OSD_DIGEST_MISMATCH", "FILE_NOT_FOUND", "OSD_DIGEST_MISMATCH" },
                report["assignments"]!.AsArray().Select(a => a!["status"]!.GetValue<string>()));
        }
        finally { folder.Delete(true); }
    }
}
