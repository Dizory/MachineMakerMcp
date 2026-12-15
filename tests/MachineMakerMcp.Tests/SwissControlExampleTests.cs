using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol.Client;

namespace MachineMakerMcp.Tests;

public sealed class SwissControlExampleTests
{
    private const string ManifestPin = "216f5b201474d4660f3b2452bf9c72493904994241c062a8a0ca1cb3bac228d5";

    [Fact]
    public async Task DiscoversSwissWorkflowWithoutInvokingTools()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var entry = Environment.GetEnvironmentVariable("MM_TEST_SERVER") ?? typeof(OsdTools).Assembly.Location;
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Name = "Swiss catalog", Command = "dotnet", Arguments = [entry], WorkingDirectory = Path.GetTempPath()
        }), cancellationToken: timeout.Token);
        var tools = (await client.ListToolsAsync(cancellationToken: timeout.Token)).ToDictionary(t => t.Name);
        var instructions = client.ServerInstructions;
        Assert.NotNull(instructions);
        int offset = 0;
        foreach (var name in new[] { "prepare_swiss_control_example", "assemble_swiss_osd_package",
                     "audit_machine_files", "check_ch_pair" })
        {
            Assert.True(tools.ContainsKey(name));
            int position = instructions.IndexOf(name, offset, StringComparison.Ordinal);
            Assert.True(position >= 0, name);
            offset = position + name.Length;
        }
        foreach (var field in new[] { "assemblyArguments", "headAuditArguments", "controlChPairArguments",
                     "customHead", "preview_swiss_osd_package", "allowEmptyAxis" })
            Assert.Contains(field, instructions);
        string? Hint(string tool, string key) => tools[tool].ProtocolTool.InputSchema
            .GetProperty("properties").GetProperty(key).GetProperty("description").GetString();
        Assert.Contains("acceptanceSetup", tools["prepare_swiss_control_example"].Description);
        Assert.Contains("usesDefaultHolderPositions", Hint("prepare_swiss_control_example", "customHead"));
        Assert.Contains("manifestPath", tools["create_osd_package"].Description);
        Assert.Contains("allowEmptyAxis", Hint("assemble_swiss_osd_package", "nodeImages"));
        Assert.Contains("controlChPairUnavailable", tools["assemble_swiss_osd_package"].Description);
        Assert.Contains("expectedImages", Hint("audit_machine_files", "requiredBodies"));
        Assert.Contains("designDeg", Hint("audit_machine_files", "swissHeadAnglesDeg"));
        Assert.Contains("controlChPairArguments", tools["check_ch_pair"].Description);
    }

    [Fact]
    public async Task PreparesPinnedArgumentsAndIndependentTemporaryCopies()
    {
        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var existing = Directory.GetDirectories(temp, "MachineMakerSwissImages-*").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            JsonElement first = await Prepare();
            string directory = ReadDirectory(first);
            string manifest = CheckPackage(first, directory);

            JsonElement second = await Prepare();
            string secondDirectory = ReadDirectory(second);
            Assert.NotEqual(directory, secondDirectory, StringComparer.OrdinalIgnoreCase);
            string secondManifest = CheckPackage(second, secondDirectory);

            File.Delete(manifest);
            Assert.Equal(ManifestPin, HashFile(secondManifest));
        }
        finally
        {
            foreach (string directory in created)
            {
                foreach (string file in Directory.EnumerateFiles(directory, "*.osd")) File.Delete(file);
                File.Delete(Path.Combine(directory, "assembly.mm.json"));
                Directory.Delete(directory);
            }
        }

        string ReadDirectory(JsonElement result)
        {
            string path = ReadString(result, "directory");
            Assert.True(Path.IsPathFullyQualified(path), path);
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            Assert.Equal(temp, Path.GetDirectoryName(path), StringComparer.OrdinalIgnoreCase);
            Assert.StartsWith("MachineMakerSwissImages-", Path.GetFileName(path), StringComparison.Ordinal);
            Assert.False(existing.Contains(path), path);
            Assert.True(created.Add(path), path);
            return path;
        }
    }

    private static async Task<JsonElement> Prepare() =>
        JsonSerializer.Deserialize<JsonElement>(await OsdTools.PrepareSwissControlExample());

    private static string CheckPackage(JsonElement result, string directory)
    {
        Assert.Equal("mm.swiss-control-example/1", ReadString(result, "schema"));
        Assert.False(result.TryGetProperty("headImageArguments", out _));
        Assert.True(result.GetProperty("temporary").GetBoolean());
        foreach (string flag in new[] { "machineCoreVerified", "camVerified", "editorVerified", "motionChecked", "chChecked" })
            Assert.False(result.GetProperty(flag).GetBoolean(), flag);
        Assert.Equal(ManifestPin, ReadString(result, "manifestSha256"));

        var files = Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string manifest = Assert.Single(files, path => Path.GetFileName(path) == "assembly.mm.json");
        Assert.Equal(13, files.Count);
        Assert.Equal(12, files.Count(path => Path.GetExtension(path) == ".osd"));
        Assert.Equal(ManifestPin, HashFile(manifest));
        files.Remove(manifest);

        using var document = JsonDocument.Parse(File.ReadAllBytes(manifest));
        var models = document.RootElement.GetProperty("models");
        Assert.Equal(4, models.GetArrayLength());
        foreach (var model in models.EnumerateArray())
        {
            string path = ReadString(model, "path");
            Assert.False(Path.IsPathRooted(path), path);
            CheckFile(Path.GetFullPath(path, Path.GetDirectoryName(manifest)!), ReadString(model, "sha256"));
        }

        foreach (string field in new[] { "previewArguments", "imageArguments", "assemblyArguments" })
        {
            var args = result.GetProperty(field);
            string path = ReadString(args, "path");
            Assert.True(Path.IsPathFullyQualified(path), path);
            Assert.Equal(manifest, Path.GetFullPath(path), StringComparer.OrdinalIgnoreCase);
            Assert.Equal(ManifestPin, ReadString(args, "manifestSha256"));
            var setup = args.GetProperty("setup");
            Assert.Equal(45.25, setup.GetProperty("initialDeg").GetDouble());
            Assert.Equal(0d, setup.GetProperty("designDeg").GetDouble());
            Assert.Equal(10d, setup.GetProperty("thicknessMm").GetDouble());
            Assert.Equal(new[] { 12.5, -25.25, 37.75 },
                setup.GetProperty("centerInX1Mm").EnumerateArray().Select(value => value.GetDouble()));
            var transform = args.GetProperty("assemblyToX1");
            Assert.Equal("X1", ReadString(transform, "frame"));
            Assert.Equal("mm", ReadString(transform, "units"));
            Assert.Equal(new[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 },
                transform.GetProperty("matrixRowMajor").EnumerateArray().Select(value => value.GetInt32()));
            Assert.Equal(new[] { ("/Items/0", "rotating"), ("/Items/1", "fixed"), ("/Items/2", "rotating"), ("/Items/3", "fixed") },
                args.GetProperty("bindings").EnumerateArray()
                    .Select(binding => (ReadString(binding, "nodeId"), ReadString(binding, "branch")))
                    .OrderBy(binding => binding.Item1, StringComparer.Ordinal));
            if (field == "previewArguments")
                continue;
            Assert.True(args.GetProperty("groupByBranch").GetBoolean());
            Assert.True(args.GetProperty("rebaseTranslations").GetBoolean());
        }

        var assembly = result.GetProperty("assemblyArguments");
        var axes = assembly.GetProperty("expectedAxes").EnumerateArray();
        Assert.Equal(new[] { "B", "C1", "C2", "X1", "X2", "Y1", "Y2", "Z1", "Z2" },
            axes.Select(axis => ReadString(axis, "axis")).OrderBy(axis => axis, StringComparer.Ordinal));
        var head = Assert.Single(axes, axis => ReadString(axis, "axis") == "B");
        Assert.Equal("Manual", ReadString(head, "control"));
        Assert.Equal(45.25, head.GetProperty("home").GetDouble());
        Assert.Equal(90d, head.GetProperty("max").GetDouble());

        CheckImages("spindleImages", "axis", "axis-local", ["C1", "C2"]);
        CheckImages("nodeImages", "role", "node-local", ["Base", "X2", "Y1", "Y2", "Z1", "Z2"]);
        Assert.Empty(files);
        return manifest;

        void CheckImages(string field, string idField, string frame, string[] ids)
        {
            var images = assembly.GetProperty(field).EnumerateArray();
            Assert.Equal(ids, images.Select(image => ReadString(image, idField)).OrderBy(id => id, StringComparer.Ordinal));
            foreach (var image in images)
            {
                string path = ReadString(image, "path");
                Assert.Equal(ReadString(image, idField) + ".osd", Path.GetFileName(path));
                Assert.Equal("mm", ReadString(image, "units"));
                Assert.Equal(frame, ReadString(image, "frame"));
                Assert.True(Path.IsPathFullyQualified(path), path);
                CheckFile(Path.GetFullPath(path), ReadString(image, "sourceSha256"));
            }
        }

        void CheckFile(string path, string pin)
        {
            Assert.True(files.Remove(path), path);
            Assert.Equal(pin, HashFile(path));
        }
    }

    private static string ReadString(JsonElement element, string property) =>
        Assert.IsType<string>(element.GetProperty(property).GetString());

    private static string HashFile(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
}
