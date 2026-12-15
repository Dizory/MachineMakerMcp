using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class StepOsdImportTests : IDisposable
{
    private const string Model = "0123456789abcdef0123456789abcdef.OSD";
    private const string OtherModel = "fedcba9876543210fedcba9876543210.OSD";
    private static readonly string SourceDigest = Digest("Synthetic STEP source"u8);
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-step-osd-");

    [Fact]
    public async Task GeneralImportChecksDigestAndStructureBeforeStartingConverter()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(folder.FullName, "part.stp");
        var invalid = new byte[StepWorker.SourceLimit + 1];
        await File.WriteAllBytesAsync(path, invalid);
        var changed = await Assert.ThrowsAsync<McpException>(() => StepTools.ConvertStepToOsd(path, SourceDigest));
        Assert.Equal("STEP_DIGEST_MISMATCH", changed.Message);
        var malformed = await Assert.ThrowsAsync<McpException>(() => StepTools.ConvertStepToOsd(path, Digest(invalid)));
        Assert.Equal("STEP_STRUCTURE_FORMAT", malformed.Message);
    }

    [Fact]
    public void GeneralManifestAcceptsOneModel()
    {
        if (!OperatingSystem.IsWindows()) return;

        CreateExport(Part(Model), Model);

        using var manifest = JsonDocument.Parse(BuildManifest(general: true));
        var root = manifest.RootElement;
        Assert.Equal("mm.assembly/1", root.GetProperty("schema").GetString());
        var node = Assert.Single(root.GetProperty("nodes").EnumerateArray());
        var model = Assert.Single(root.GetProperty("models").EnumerateArray());
        Assert.Equal(Model, node.GetProperty("model").GetString());
        Assert.Equal(Model, model.GetProperty("path").GetString());
        Assert.Equal(Digest("Synthetic OSD"u8), model.GetProperty("sha256").GetString());
    }

    [Theory]
    [InlineData(OtherModel, Model)]
    [InlineData("", null)]
    public void GeneralManifestRejectsInvalidModelOutput(string reference, string? file)
    {
        if (!OperatingSystem.IsWindows()) return;

        CreateExport(Part(reference), file is null ? [] : [file]);

        Assert.Throws<InvalidDataException>(() => BuildManifest(general: true));
    }

    [Fact]
    public void FixtureManifestRejectsArbitraryDigest()
    {
        if (!OperatingSystem.IsWindows()) return;

        CreateExport(new { Name = "Assembly", Model = "", Items = new[] { Part(""), Part(Model), Part(OtherModel) } },
            Model, OtherModel);

        StepWorker.BuildManifest(folder.FullName, "19", StepWorker.Pair, general: false);
        Assert.Throws<InvalidDataException>(() => BuildManifest(general: false));
    }

    private static object Part(string model) => new { Name = "Part", Model = model, Items = "" };

    private void CreateExport(object tree, params string[] models)
    {
        string export = Directory.CreateDirectory(Path.Combine(folder.FullName, "export")).FullName;
        File.WriteAllBytes(Path.Combine(folder.FullName, "pair.step"), "Synthetic STEP source"u8.ToArray());
        foreach (string model in models)
            File.WriteAllBytes(Path.Combine(export, model), "Synthetic OSD"u8.ToArray());
        File.WriteAllText(Path.Combine(export, "pair.step.JSON"), JsonSerializer.Serialize(tree));
    }

    private byte[] BuildManifest(bool general) => StepWorker.BuildManifest(folder.FullName, "19", SourceDigest, general);

    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public void Dispose() => folder.Delete(true);
}
