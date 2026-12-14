using System.Runtime.InteropServices;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class StepWorkerOutputTests : IDisposable
{
    private const string PairDigest = "ba441a7c8096fdaf5e0a82a1860688ba11be547af091eb50131e10b2ef5db2e0";
    private const string FirstModel = "0123456789abcdef0123456789abcdef.OSD";
    private const string SecondModel = "fedcba9876543210fedcba9876543210.OSD";
    private const string TreeName = "pair.step.JSON";
    private const string LogName = "LogSTEP.txt";
    private const int FileLimit = 4 * 1024 * 1024;
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-step-output-");

    [Fact]
    public void RejectsMissingModelFile()
    {
        if (!OperatingSystem.IsWindows()) return;

        CreateExport();
        File.Delete(ExportPath(SecondModel));

        Assert.Throws<InvalidDataException>(() => BuildManifest());
    }

    [Theory]
    [InlineData("ffffffffffffffffffffffffffffffff.OSD")]
    [InlineData("./" + SecondModel)]
    [InlineData("../export/" + SecondModel)]
    [InlineData("FEDCBA9876543210fedcba9876543210.OSD")]
    [InlineData("fedcba9876543210fedcba9876543210.osd")]
    public void RejectsModelReferenceThatDoesNotMatchAnExportName(string reference)
    {
        if (!OperatingSystem.IsWindows()) return;

        CreateExport();
        WriteTree(second: reference);

        Assert.Throws<InvalidDataException>(() => BuildManifest());
    }

    [Fact]
    public void RejectsRepeatedModelReference()
    {
        if (!OperatingSystem.IsWindows()) return;

        CreateExport();
        WriteTree(second: FirstModel);

        Assert.Throws<InvalidDataException>(() => BuildManifest());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RejectsUnexpectedFileSystemEntry(bool inExport, bool isDirectory)
    {
        if (!OperatingSystem.IsWindows()) return;

        CreateExport();
        string path = inExport ? ExportPath("unexpected") : Path.Combine(JobPath, "unexpected");
        if (isDirectory)
            Directory.CreateDirectory(path);
        else
            File.WriteAllText(path, "unexpected");

        Assert.Throws<InvalidDataException>(() => BuildManifest());
    }

    [Fact]
    public void RejectsUnknownTreeProperty()
    {
        if (!OperatingSystem.IsWindows()) return;

        CreateExport();
        WriteTree(extraProperties: ",\"Unexpected\":true");

        Assert.Throws<InvalidDataException>(() => BuildManifest());
    }

    [Fact]
    public void RejectsDuplicateTreeProperty()
    {
        if (!OperatingSystem.IsWindows()) return;

        CreateExport();
        WriteTree(extraProperties: ",\"Name\":\"Assembly\"");

        Assert.ThrowsAny<JsonException>(() => BuildManifest());
    }

    [Theory]
    [InlineData(TreeName)]
    [InlineData(FirstModel)]
    [InlineData(LogName)]
    public void RejectsExportFileLargerThanFourMiB(string fileName)
    {
        if (!OperatingSystem.IsWindows()) return;

        CreateExport();
        using (var stream = File.OpenWrite(ExportPath(fileName)))
            stream.SetLength(FileLimit + 1);

        var error = Assert.Throws<McpException>(() => BuildManifest());
        Assert.Equal("STEP_TOO_LARGE", error.Message);
    }

    [Fact]
    public void RejectsSerializedManifestLargerThanFourMiB()
    {
        if (!OperatingSystem.IsWindows()) return;

        CreateExport();
        // The default JSON encoder expands each literal '<' into six ASCII bytes.
        WriteTree(assemblyName: new string('<', FileLimit / 6 + 1));

        Assert.Throws<InvalidDataException>(() => BuildManifest());
    }

    [Fact]
    public void Accepts65536DiagnosticsAcrossLogs()
    {
        if (!OperatingSystem.IsWindows()) return;

        CreateExport();
        WriteErrors(Path.Combine(JobPath, LogName), 32_768);
        WriteErrors(ExportPath(LogName), 32_768);

        using var manifest = JsonDocument.Parse(BuildManifest());
        Assert.Equal(65_536, manifest.RootElement.GetProperty("diagnostics").GetArrayLength());
    }

    [Fact]
    public void Rejects65537DiagnosticsAcrossLogs()
    {
        if (!OperatingSystem.IsWindows()) return;

        CreateExport();
        WriteErrors(Path.Combine(JobPath, LogName), 32_768);
        WriteErrors(ExportPath(LogName), 32_769);

        Assert.Throws<InvalidDataException>(() => BuildManifest());
    }

    [Fact]
    public void RejectsHardLinkedModelFile()
    {
        if (!OperatingSystem.IsWindows() || new DriveInfo(folder.Root.FullName).DriveFormat != "NTFS")
            return;

        CreateExport();
        // Keep the second name outside the worker's job so it cannot fail on an extra entry.
        string alias = Path.Combine(folder.FullName, "alias.OSD");
        Assert.True(CreateHardLinkW(alias, ExportPath(FirstModel), IntPtr.Zero),
            $"CreateHardLinkW failed with Win32 error {Marshal.GetLastPInvokeError()}.");

        var error = Assert.Throws<McpException>(() => BuildManifest());
        Assert.Equal("STEP_PATH", error.Message);
    }

    private string JobPath => Path.Combine(folder.FullName, "job");

    private string ExportPath(string fileName) => Path.Combine(JobPath, "export", fileName);

    private void CreateExport()
    {
        Directory.CreateDirectory(Path.Combine(JobPath, "export"));
        File.WriteAllText(Path.Combine(JobPath, "pair.step"), "Synthetic source");
        File.WriteAllText(ExportPath(FirstModel), "first");
        File.WriteAllText(ExportPath(SecondModel), "second");
        WriteTree();
    }

    private void WriteTree(string second = SecondModel, string extraProperties = "", string assemblyName = "Assembly")
    {
        File.WriteAllText(ExportPath(TreeName), $$"""
            {
                "Name": "{{assemblyName}}",
                "Model": "",
                "Items": [
                    { "Name": "Group", "Model": "", "Items": "" },
                    { "Name": "First", "Model": "{{FirstModel}}", "Items": "" },
                    { "Name": "Second", "Model": {{JsonSerializer.Serialize(second)}}, "Items": "" }
                ]
                {{extraProperties}}
            }
            """);
    }

    private static void WriteErrors(string path, int count)
    {
        using var writer = File.CreateText(path);
        for (int line = 0; line < count; line++)
            writer.Write("ERR:\n");
    }

    private byte[] BuildManifest() => StepWorker.BuildManifest(JobPath, "19", PairDigest);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr reserved);

    public void Dispose() => folder.Delete(true);
}
