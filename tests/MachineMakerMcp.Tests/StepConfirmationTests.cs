using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class StepConfirmationTests : IAsyncLifetime
{
    private const string Manifest = "pair.mm.json";
    private const string FirstModel = "0123456789abcdef0123456789abcdef.OSD";
    private const string SecondModel = "fedcba9876543210fedcba9876543210.OSD";
    private static readonly string SourceDigest = Digest("synthetic STEP source"u8);
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-step-confirm-test-");
    private readonly StepSession session = new();
    private string? confirmedDirectory;

    [Fact]
    public async Task ConfirmsOnlyUnitsInAnIndependentTemporaryResult()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, pin) = RegisterImport();
        using var response = await Confirm(path, pin);
        var result = response.RootElement;
        var confirmedPath = result.GetProperty("manifestPath").GetString()!;
        var confirmedPin = result.GetProperty("manifestSha256").GetString()!;
        var confirmedBytes = File.ReadAllBytes(confirmedPath);

        Assert.Equal(6, result.EnumerateObject().Count());
        Assert.Equal(SourceDigest, result.GetProperty("sourceSha256").GetString());
        Assert.Equal(pin, result.GetProperty("inputManifestSha256").GetString());
        Assert.Equal(Digest(confirmedBytes), confirmedPin);
        Assert.Equal("mm", result.GetProperty("units").GetString());
        Assert.True(result.GetProperty("temporary").GetBoolean());
        Assert.True(Path.IsPathFullyQualified(confirmedPath));
        Assert.NotEqual(Path.GetDirectoryName(path), confirmedDirectory, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Manifest, Path.GetFileName(confirmedPath));
        Assert.Equal(ManifestBytes("mm"), confirmedBytes);
        Assert.Equal(ManifestBytes("unknown"), File.ReadAllBytes(path));
        Assert.Equal(new[] { FirstModel, SecondModel, Manifest },
            Directory.EnumerateFileSystemEntries(confirmedDirectory!).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        foreach (string model in new[] { FirstModel, SecondModel })
            Assert.Equal(File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(path)!, model)),
                File.ReadAllBytes(Path.Combine(confirmedDirectory!, model)));

        await Reject(confirmedPath, confirmedPin, "mm", "STEP_IMPORT_REQUIRED");
        await session.EndSession();
        Assert.False(Directory.Exists(confirmedDirectory));
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("cm")]
    [InlineData("MM")]
    [InlineData("mm ")]
    public async Task RequiresExplicitMillimetres(string units)
    {
        var (path, pin) = RegisterImport();
        await Reject(path, pin, units, "STEP_UNITS_REQUIRED");
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("000000000000000000000000000000000000000000000000000000000000000g")]
    public async Task RequiresCanonicalDigest(string pin)
    {
        var (path, _) = RegisterImport();
        await Reject(path, pin, "mm", "STEP_DIGEST_FORMAT");
    }

    [Fact]
    public async Task RejectsAnIdenticalManifestAtAnUnregisteredPath()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, pin) = RegisterImport();
        string copy = Path.Combine(folder.FullName, Manifest);
        File.Copy(path, copy);
        await Reject(copy, pin, "mm", "STEP_IMPORT_REQUIRED");
    }

    [Fact]
    public async Task RejectsManifestFromAnotherSession()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, pin) = RegisterImport();
        var anotherSession = new StepSession();
        var error = await Assert.ThrowsAsync<McpException>(() =>
            anotherSession.Confirm(path, pin, "mm", CancellationToken.None));
        Assert.Equal("STEP_IMPORT_REQUIRED", error.Message);
    }

    [Fact]
    public async Task RejectsStaleManifestPin()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, _) = RegisterImport();
        await Reject(path, Digest("stale manifest"u8), "mm", "STEP_MANIFEST_MISMATCH");
    }

    [Fact]
    public async Task RejectsReplacedManifestWithEitherPin()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, pin) = RegisterImport();
        var replacement = ManifestBytes("mm");
        File.WriteAllBytes(path, replacement);
        await Reject(path, pin, "mm", "STEP_MANIFEST_MISMATCH");
        await Reject(path, Digest(replacement), "mm", "STEP_MANIFEST_MISMATCH");
    }

    [Fact]
    public async Task RejectsChangedOsdBytes()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, pin) = RegisterImport();
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(path)!, FirstModel), "changed"u8.ToArray());
        await Reject(path, pin, "mm", "OSD_DIGEST_MISMATCH");
    }

    [Fact]
    public async Task RejectsUnexpectedOutputFile()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, pin) = RegisterImport();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "extra.txt"), "extra");
        await Reject(path, pin, "mm", "STEP_OUTPUT_INVALID");
    }

    [Fact]
    public async Task RejectsMissingModelFile()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, pin) = RegisterImport();
        File.Delete(Path.Combine(Path.GetDirectoryName(path)!, FirstModel));
        await Reject(path, pin, "mm", "STEP_OUTPUT_INVALID");
    }

    [Fact]
    public async Task RejectsImportedManifestWithConverterDiagnostics()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, pin) = RegisterImport(withDiagnostics: true);
        await Reject(path, pin, "mm", "STEP_OUTPUT_INVALID");
    }

    [Fact]
    public async Task HonorsCancellationBeforeConfirmation()
    {
        var (path, pin) = RegisterImport();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.Confirm(path, pin, "mm", new CancellationToken(canceled: true)));
        Assert.Equal(pin, Digest(File.ReadAllBytes(path)));
    }

    [Fact]
    public async Task EndSessionPreservesChangedAndAddedFilesInConfirmedDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, pin) = RegisterImport();
        using var response = await Confirm(path, pin);
        string changedModel = Path.Combine(confirmedDirectory!, FirstModel);
        string added = Path.Combine(confirmedDirectory!, "notes.txt");
        try
        {
            File.WriteAllText(changedModel, "changed");
            File.WriteAllText(added, "notes");

            await session.EndSession();

            Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
            Assert.Equal("changed", File.ReadAllText(changedModel));
            Assert.Equal("notes", File.ReadAllText(added));
            Assert.False(File.Exists(Path.Combine(confirmedDirectory!, Manifest)));
            Assert.False(File.Exists(Path.Combine(confirmedDirectory!, SecondModel)));
        }
        finally
        {
            if (Directory.Exists(confirmedDirectory))
            {
                File.Delete(changedModel);
                File.Delete(added);
                if (!Directory.EnumerateFileSystemEntries(confirmedDirectory!).Any())
                    Directory.Delete(confirmedDirectory!);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwissPlacementRequiresTheConfirmedSnapshotInTheSameSession(bool localize)
    {
        if (!OperatingSystem.IsWindows()) return;

        var (original, oldPin) = RegisterImport();
        using var confirmation = await Confirm(original, oldPin);
        var path = confirmation.RootElement.GetProperty("manifestPath").GetString()!;
        var pin = confirmation.RootElement.GetProperty("manifestSha256").GetString()!;

        async Task Expect(StepSession owner, string file, string hash, string code)
        {
            var failure = await Assert.ThrowsAsync<McpException>(() =>
                owner.PlaceSwiss(file, hash, default, default, default, CancellationToken.None, localize));
            Assert.Equal(code, failure.Message);
        }

        await Expect(session, original, oldPin, "STEP_CONFIRMATION_REQUIRED");
        await Expect(new StepSession(), path, pin, "STEP_CONFIRMATION_REQUIRED");
        await Expect(session, path, oldPin, "STEP_MANIFEST_MISMATCH");
        await Expect(session, path, pin[..63], "STEP_DIGEST_FORMAT");
        await Expect(session, path, pin, "STEP_OUTPUT_INVALID"); // Registered test data contains no OSD mesh.
        var bytes = File.ReadAllBytes(path);
        try
        {
            File.WriteAllBytes(path, ManifestBytes("unknown"));
            await Expect(session, path, pin, "STEP_MANIFEST_MISMATCH");
        }
        finally { File.WriteAllBytes(path, bytes); }
        var error = await Assert.ThrowsAsync<McpException>(() =>
            session.InspectGeometry(path, pin, CancellationToken.None));
        Assert.Equal("STEP_IMPORT_REQUIRED", error.Message);
        await Reject(path, pin, "mm", "STEP_IMPORT_REQUIRED");
    }

    [Fact]
    public async Task InspectionValidatesAllDigestsBeforeMeasuringTheFirstMesh()
    {
        var (path, pin) = RegisterImport();
        // The helper registers two correctly hashed text files, not actual geometry.
        var second = Path.Combine(Path.GetDirectoryName(path)!, SecondModel);
        File.WriteAllText(second, "altered");
        var mismatch = await Assert.ThrowsAsync<McpException>(() =>
            session.InspectGeometry(path, pin, CancellationToken.None));
        Assert.Equal("OSD_DIGEST_MISMATCH", mismatch.Message);
        File.WriteAllBytes(second, "second"u8.ToArray());
        var invalid = await Assert.ThrowsAsync<McpException>(() =>
            session.InspectGeometry(path, pin, CancellationToken.None));
        Assert.Equal("STEP_OUTPUT_INVALID", invalid.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.InspectGeometry(path, pin, new CancellationToken(canceled: true)));
    }

    private (string Path, string Pin) RegisterImport(bool withDiagnostics = false)
    {
        var directory = folder.CreateSubdirectory("import");
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [FirstModel] = Write(FirstModel, "first"u8),
            [SecondModel] = Write(SecondModel, "second"u8),
            [Manifest] = Write(Manifest, ManifestBytes("unknown", withDiagnostics))
        };
        session.Register(directory.FullName, files, SourceDigest);
        return (Path.Combine(directory.FullName, Manifest), files[Manifest]);

        string Write(string name, ReadOnlySpan<byte> bytes)
        {
            File.WriteAllBytes(Path.Combine(directory.FullName, name), bytes);
            return Digest(bytes);
        }
    }

    private async Task<JsonDocument> Confirm(string path, string pin)
    {
        var response = JsonDocument.Parse(await session.Confirm(path, pin, "mm", CancellationToken.None));
        confirmedDirectory = Path.GetDirectoryName(response.RootElement.GetProperty("manifestPath").GetString());
        return response;
    }

    private async Task Reject(string path, string pin, string units, string code)
    {
        var error = await Assert.ThrowsAsync<McpException>(() =>
            session.Confirm(path, pin, units, CancellationToken.None));
        Assert.Equal(code, error.Message);
    }

    private static byte[] ManifestBytes(string units, bool withDiagnostics = false)
    {
        object[] diagnostics = withDiagnostics ? [new { code = "converter_error", line = 1 }] : [];
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "mm.assembly/1",
            units,
            nodes = new[]
            {
                new { id = "", parent = (string?)null, name = "Assembly", model = (string?)null },
                new { id = "/Items/0", parent = (string?)"", name = "Group", model = (string?)null },
                new { id = "/Items/0/Items/0", parent = (string?)"/Items/0", name = "First", model = (string?)FirstModel },
                new { id = "/Items/0/Items/1", parent = (string?)"/Items/0", name = "Second", model = (string?)SecondModel }
            },
            models = new[]
            {
                new { path = FirstModel, sha256 = Digest("first"u8), ch = "not_requested" },
                new { path = SecondModel, sha256 = Digest("second"u8), ch = "not_requested" }
            },
            diagnostics
        });
    }

    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        try { await session.EndSession(); }
        finally
        {
            if (Directory.Exists(folder.FullName))
                folder.Delete(recursive: true);
        }
    }
}
