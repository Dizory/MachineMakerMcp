using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class StepImportTests : IDisposable
{
    private const string PairDigest = "ba441a7c8096fdaf5e0a82a1860688ba11be547af091eb50131e10b2ef5db2e0";
    private const string FirstModel = "0123456789abcdef0123456789abcdef.OSD";
    private const string SecondModel = "fedcba9876543210fedcba9876543210.OSD";
    private static readonly string UnrelatedDigest = new('0', 64);
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-step-");

    [Fact]
    public async Task HonorsCancellationBeforeDigestAndPathValidation()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StepTools.ImportStepAssembly("relative.txt", "invalid", new CancellationToken(true)));
    }

    [Fact]
    public async Task RequiresExactlySixtyFourLowercaseHexCharactersBeforePathValidation()
    {
        foreach (var digest in new[] { "", UnrelatedDigest[..^1], UnrelatedDigest + "0", "A" + UnrelatedDigest[1..],
                                      "g" + UnrelatedDigest[1..], UnrelatedDigest[..^1] + "\n", UnrelatedDigest + "\n" })
            await Reject("relative.txt", digest, "STEP_DIGEST_FORMAT");
    }

    [Theory]
    [InlineData("relative.step")]
    [InlineData(@"\models\input.step")]
    [InlineData(@"\\host\share\input.step")]
    [InlineData(@"\\?\C:\input.step")]
    [InlineData("C:/models/../input.step")]
    [InlineData("C:/models/input.step.txt")]
    public Task RequiresLocalAbsoluteStepPath(string path) =>
        Reject(path, UnrelatedDigest, "STEP_PATH");

    [Fact]
    public async Task ChecksSnapshotBeforeComparingDigest()
    {
        if (!OperatingSystem.IsWindows()) return;

        var path = Path.Combine(folder.FullName, "input.step");
        await Reject(path, UnrelatedDigest, "STEP_NOT_FOUND");
        await File.WriteAllBytesAsync(path, new byte[4999]);
        await Reject(path, UnrelatedDigest, "STEP_TOO_LARGE");
    }

    [Theory]
    [InlineData(".step", 3757)]
    [InlineData(".stp", 4998)]
    public async Task RejectsWrongDigestThenRejectsUnrecognizedBytesWithMatchingDigest(string extension, int size)
    {
        if (!OperatingSystem.IsWindows()) return;

        var path = Path.Combine(folder.FullName, "input" + extension);
        var bytes = new byte[size];
        await File.WriteAllBytesAsync(path, bytes);
        await Reject(path, UnrelatedDigest, "STEP_DIGEST_MISMATCH");
        await Reject(path, Digest(bytes), "STEP_FIXTURE_REQUIRED");
    }

    [Fact]
    public void ManifestUsesTreeOrderAndSanitizesLogDiagnostics()
    {
        if (!OperatingSystem.IsWindows()) return;

        var export = folder.CreateSubdirectory("export");
        File.WriteAllText(Path.Combine(folder.FullName, "pair.step"), "Synthetic source");
        File.WriteAllBytes(Path.Combine(export.FullName, FirstModel), "first"u8.ToArray());
        File.WriteAllBytes(Path.Combine(export.FullName, SecondModel), "second"u8.ToArray());
        File.WriteAllText(Path.Combine(folder.FullName, "LogSTEP.txt"), "\uFEFFinformation\r\n ERR: indented\r\nERR: first detail");
        File.WriteAllText(Path.Combine(export.FullName, "(LogSTEP).txt"), "ERR: second detail\u2028information\nERR: third detail");

        using var reversed = ReadManifest(export, SecondModel, FirstModel);
        using var forward = ReadManifest(export, FirstModel, SecondModel);
        var reversedModels = reversed.RootElement.GetProperty("models");
        var forwardModels = forward.RootElement.GetProperty("models");
        Assert.Equal(2, reversedModels.GetArrayLength());
        Assert.Equal(2, forwardModels.GetArrayLength());
        Assert.Equal(SecondModel, reversedModels[0].GetProperty("path").GetString());
        Assert.Equal(FirstModel, reversedModels[1].GetProperty("path").GetString());
        Assert.Equal(FirstModel, forwardModels[0].GetProperty("path").GetString());
        Assert.Equal(SecondModel, forwardModels[1].GetProperty("path").GetString());
        Assert.Equal(Digest("second"u8), reversedModels[0].GetProperty("sha256").GetString());
        Assert.Equal(Digest("first"u8), reversedModels[1].GetProperty("sha256").GetString());
        Assert.All(reversedModels.EnumerateArray(), model =>
            Assert.Equal("not_requested", model.GetProperty("ch").GetString()));

        var nodes = reversed.RootElement.GetProperty("nodes");
        Assert.Equal(["", "/Items/0", "/Items/0/Items/0", "/Items/0/Items/1"],
            nodes.EnumerateArray().Select(node => node.GetProperty("id").GetString()!).ToArray());
        Assert.Equal("/Items/0", nodes[2].GetProperty("parent").GetString());
        Assert.Equal(SecondModel, nodes[2].GetProperty("model").GetString());
        Assert.Equal("mm.assembly/1", reversed.RootElement.GetProperty("schema").GetString());
        Assert.Equal("unknown", reversed.RootElement.GetProperty("units").GetString());

        var diagnostics = reversed.RootElement.GetProperty("diagnostics");
        Assert.Equal([3, 1, 3],
            diagnostics.EnumerateArray().Select(diagnostic => diagnostic.GetProperty("line").GetInt32()).ToArray());
        Assert.All(diagnostics.EnumerateArray(), diagnostic =>
        {
            Assert.Equal("converter_error", diagnostic.GetProperty("code").GetString());
            Assert.Equal(2, diagnostic.EnumerateObject().Count());
        });
        Assert.Equal(diagnostics.GetRawText(), forward.RootElement.GetProperty("diagnostics").GetRawText());
    }

    private JsonDocument ReadManifest(DirectoryInfo export, string first, string second)
    {
        var tree = new
        {
            Name = "Assembly", Model = "", Items = new[]
            {
                new
                {
                    Name = "Group", Model = "", Items = new[]
                    {
                        new { Name = "First", Model = first, Items = "" },
                        new { Name = "Second", Model = second, Items = "" }
                    }
                }
            }
        };
        File.WriteAllBytes(Path.Combine(export.FullName, "pair.step.JSON"), JsonSerializer.SerializeToUtf8Bytes(tree));
        return JsonDocument.Parse(StepWorker.BuildManifest(folder.FullName, "19", PairDigest));
    }

    private static async Task Reject(string path, string digest, string code)
    {
        var error = await Assert.ThrowsAsync<McpException>(() => StepTools.ImportStepAssembly(path, digest));
        Assert.Equal(code, error.Message);
    }

    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public void Dispose() => folder.Delete(true);
}
