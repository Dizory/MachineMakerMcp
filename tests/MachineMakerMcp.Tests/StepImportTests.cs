using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class StepImportTests : IDisposable
{
    private const string PairDigest = "ba441a7c8096fdaf5e0a82a1860688ba11be547af091eb50131e10b2ef5db2e0";
    private const string PairCentimetresDigest = "a9d85e3bbdb4fc190ef883058bfea3fdd08f1b7519cc421fb61e348d92c6fa59";
    private const string PairMetresDigest = "20d1aebcb24b5ae5657fd4c8c1f5d0884e65dacff328edc54a8474dcfc1577a8";
    private const string TwinCentimetresCD = "e088ee606236ea1990f43f3464501fc15abfb0b926cfbfed15f976d665c1341b";
    private const string TwinCentimetresDC = "1a283b28d2d2c5eb35e860b5f292cc289e6ae455ab4133ecf381f029a7aabdc3";
    private const string TwinMetresCD = "eaf65756e92a8ba264f21d8788e24e7488acdd56833e1ced542ca8c157268b39";
    private const string TwinMetresDC = "cdb20163ceb01925551fb6540a75172deaa09e61ff55f5a36f17a0dfab0a04b0";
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

    [Theory]
    [InlineData(PairCentimetresDigest, 3757, 3751)]
    [InlineData(PairMetresDigest, 3751, 3757)]
    public void PairUnitVariantsRequireTheirExactPinnedLengths(string digest, int length, int otherVariantLength)
    {
        Assert.True(StepWorker.Supports(digest, length));
        Assert.False(StepWorker.Supports(digest, length - 1));
        Assert.False(StepWorker.Supports(digest, length + 1));
        Assert.False(StepWorker.Supports(digest, otherVariantLength));
        Assert.False(StepWorker.Supports(UnrelatedDigest, length));
    }

    [Theory]
    [InlineData(PairCentimetresDigest, "19", 4, "")]
    [InlineData(PairMetresDigest, "19", 4, "")]
    [InlineData(PairCentimetresDigest, "20", 6, "/Items/0")]
    [InlineData(PairMetresDigest, "20", 6, "/Items/0")]
    public void PairUnitVariantsKeepTheVersionTreeAndUnknownManifestUnits(
        string digest, string version, int nodeCount, string modelNodeSuffix)
    {
        if (!OperatingSystem.IsWindows()) return;

        var export = CreateSyntheticPairExport();
        using var manifest = ReadManifest(export, FirstModel, SecondModel, version, digest);
        var root = manifest.RootElement;
        Assert.Equal("mm.assembly/1", root.GetProperty("schema").GetString());
        Assert.Equal("unknown", root.GetProperty("units").GetString());
        Assert.Equal([FirstModel, SecondModel], root.GetProperty("models").EnumerateArray()
            .Select(model => model.GetProperty("path").GetString()!).ToArray());
        var nodes = root.GetProperty("nodes");
        Assert.Equal(nodeCount, nodes.GetArrayLength());
        Assert.Equal([("/Items/0/Items/0" + modelNodeSuffix, FirstModel),
                      ("/Items/0/Items/1" + modelNodeSuffix, SecondModel)], nodes.EnumerateArray()
            .Where(node => node.GetProperty("model").ValueKind != JsonValueKind.Null)
            .Select(node => (node.GetProperty("id").GetString(), node.GetProperty("model").GetString())).ToArray());

        var otherVersion = version == "19" ? "20" : "19";
        Assert.Throws<InvalidDataException>(() => StepWorker.BuildManifest(folder.FullName, otherVersion, digest));
        Assert.Throws<InvalidDataException>(() => StepWorker.BuildManifest(folder.FullName, version, UnrelatedDigest));
    }

    [Theory]
    [InlineData(TwinCentimetresCD, 4998, 4992)]
    [InlineData(TwinCentimetresDC, 4998, 4992)]
    [InlineData(TwinMetresCD, 4992, 4998)]
    [InlineData(TwinMetresDC, 4992, 4998)]
    public void TwinUnitVariantsRequireTheirExactPinnedLengths(string digest, int length, int otherVariantLength)
    {
        Assert.True(StepWorker.Supports(digest, length));
        Assert.False(StepWorker.Supports(digest, length - 1));
        Assert.False(StepWorker.Supports(digest, length + 1));
        Assert.False(StepWorker.Supports(digest, otherVariantLength));
        Assert.False(StepWorker.Supports(UnrelatedDigest, length));
    }

    [Theory]
    [InlineData(TwinCentimetresCD, "CD", "19", 10)]
    [InlineData(TwinCentimetresDC, "DC", "19", 10)]
    [InlineData(TwinMetresCD, "CD", "19", 10)]
    [InlineData(TwinMetresDC, "DC", "19", 10)]
    [InlineData(TwinCentimetresCD, "CD", "20", 14)]
    [InlineData(TwinCentimetresDC, "DC", "20", 14)]
    [InlineData(TwinMetresCD, "CD", "20", 14)]
    [InlineData(TwinMetresDC, "DC", "20", 14)]
    public void TwinUnitVariantsKeepTheVersionTreeAndUnknownManifestUnits(
        string digest, string occurrenceOrder, string version, int nodeCount)
    {
        if (!OperatingSystem.IsWindows()) return;

        var export = folder.CreateSubdirectory("export");
        File.WriteAllText(Path.Combine(folder.FullName, "pair.step"), "Synthetic source");
        string[] models = [FirstModel, SecondModel, new string('a', 32) + ".OSD", new string('b', 32) + ".OSD"];
        foreach (var model in models)
            File.WriteAllText(Path.Combine(export.FullName, model), "Synthetic model");

        object c = Branch("C", models[0], models[1]);
        object d = Branch("D", models[2], models[3]);
        object[] branches = occurrenceOrder == "CD" ? [c, d] : [d, c];
        var expectedModels = occurrenceOrder == "CD" ? models : new[] { models[2], models[3], models[0], models[1] };
        var tree = Node("Assembly", "", new[] { Node("Twin", "", branches) });
        File.WriteAllBytes(Path.Combine(export.FullName, "pair.step.JSON"), JsonSerializer.SerializeToUtf8Bytes(tree));

        using var manifest = JsonDocument.Parse(StepWorker.BuildManifest(folder.FullName, version, digest));
        var root = manifest.RootElement;
        Assert.Equal("mm.assembly/1", root.GetProperty("schema").GetString());
        Assert.Equal("unknown", root.GetProperty("units").GetString());
        Assert.Equal(expectedModels, root.GetProperty("models").EnumerateArray()
            .Select(model => model.GetProperty("path").GetString()!).ToArray());
        var nodes = root.GetProperty("nodes");
        Assert.Equal(nodeCount, nodes.GetArrayLength());
        Assert.Equal(expectedModels, nodes.EnumerateArray()
            .Where(node => node.GetProperty("model").ValueKind != JsonValueKind.Null)
            .Select(node => node.GetProperty("model").GetString()!).ToArray());

        var otherVersion = version == "19" ? "20" : "19";
        Assert.Throws<InvalidDataException>(() => StepWorker.BuildManifest(folder.FullName, otherVersion, digest));
        Assert.Throws<InvalidDataException>(() => StepWorker.BuildManifest(folder.FullName, "21", digest));
        Assert.Throws<InvalidDataException>(() => StepWorker.BuildManifest(folder.FullName, version, UnrelatedDigest));
        File.Delete(Path.Combine(export.FullName, models[3]));
        Assert.Throws<InvalidDataException>(() => StepWorker.BuildManifest(folder.FullName, version, digest));

        object Branch(string name, string first, string second) =>
            Node(name, "", new[] { Node("Pair", "", new[] { Part("A", first), Part("B", second) }) });

        object Part(string name, string model)
        {
            var part = Node(name, model, "");
            return version == "19" ? part : Node(name, "", new[] { part });
        }

        static object Node(string name, string model, object items) => new { Name = name, Model = model, Items = items };
    }

    [Fact]
    public void ManifestUsesTreeOrderAndSanitizesLogDiagnostics()
    {
        if (!OperatingSystem.IsWindows()) return;

        var export = CreateSyntheticPairExport();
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

    private DirectoryInfo CreateSyntheticPairExport()
    {
        var export = folder.CreateSubdirectory("export");
        File.WriteAllText(Path.Combine(folder.FullName, "pair.step"), "Synthetic source");
        File.WriteAllBytes(Path.Combine(export.FullName, FirstModel), "first"u8.ToArray());
        File.WriteAllBytes(Path.Combine(export.FullName, SecondModel), "second"u8.ToArray());
        return export;
    }

    private JsonDocument ReadManifest(DirectoryInfo export, string first, string second,
        string version = "19", string digest = PairDigest)
    {
        var firstPart = new { Name = "First", Model = first, Items = "" };
        var secondPart = new { Name = "Second", Model = second, Items = "" };
        var tree = new
        {
            Name = "Assembly", Model = "", Items = new[]
            {
                new
                {
                    Name = "Group", Model = "", Items = version == "19"
                        ? new object[] { firstPart, secondPart }
                        : new object[]
                        {
                            new { Name = "First group", Model = "", Items = new[] { firstPart } },
                            new { Name = "Second group", Model = "", Items = new[] { secondPart } }
                        }
                }
            }
        };
        File.WriteAllBytes(Path.Combine(export.FullName, "pair.step.JSON"), JsonSerializer.SerializeToUtf8Bytes(tree));
        return JsonDocument.Parse(StepWorker.BuildManifest(folder.FullName, version, digest));
    }

    private static async Task Reject(string path, string digest, string code)
    {
        var error = await Assert.ThrowsAsync<McpException>(() => StepTools.ImportStepAssembly(path, digest));
        Assert.Equal(code, error.Message);
    }

    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public void Dispose() => folder.Delete(true);
}
