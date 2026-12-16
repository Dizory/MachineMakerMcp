using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class StepSourceTests : IDisposable
{
    private const string Header = """
        ISO-10303-21;
        HEADER;
        FILE_DESCRIPTION(('private-description'),'2;1');
        FILE_NAME('private-source-name','2026-01-01T00:00:00',('private-author'),(''),'','','');
        FILE_SCHEMA(('CONFIG_CONTROL_DESIGN'));
        ENDSEC;
        """;
    private const string Footer = "END-ISO-10303-21;";
    private const int SourceLimit = StepWorker.GeneralSourceLimit;
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-step-source-");

    [Fact]
    public async Task RecognizesSectionsAndCountsOnlySimpleProductAndAssemblyRecords()
    {
        if (!OperatingSystem.IsWindows()) return;

        var source = Header + """
            /* DATA; #999=PRODUCT(); ENDSEC; */
            DATA;
            #1=PRODUCT('private-product''s name; #99=PRODUCT(); ENDSEC;',(),$,$);
            #2=NEXT_ASSEMBLY_USAGE_OCCURRENCE('private-assembly',$,$,#1,#3,$);
            #3=CARTESIAN_POINT('',(1.,2.,3.));
            ENDSEC;
            DATA('private-section',('CONFIG_CONTROL_DESIGN'));
            #4=(NEXT_ASSEMBLY_USAGE_OCCURRENCE('complex') PRODUCT('complex'));
            #5=BINARY_VALUE("0ABCD");
            ENDSEC;
            DATA;
            #6=PRODUCT_DEFINITION('not counted',$,#1,#3);
            ENDSEC;
            """ + Footer + " /* trailing comment */\r\n";
        var bytes = Encoding.UTF8.GetBytes("\uFEFF" + source);
        var path = await WriteSource(bytes, "private-file-name.STP");
        var result = await StepTools.InspectStepSource(path);

        using var document = JsonDocument.Parse(result);
        AssertSource(document.RootElement, bytes, "STEP_FIXTURE_REQUIRED");
        AssertPart21(document.RootElement, "recognized", 3, 6, 1, 1);
        Assert.DoesNotContain("private-", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CONFIG_CONTROL_DESIGN", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Path.GetFileName(folder.FullName), result, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.Single(folder.GetFileSystemInfos());
    }

    [Theory]
    [InlineData("")]
    [InlineData("'ISO-10303-21; HEADER; FILE_DESCRIPTION(); FILE_NAME(); FILE_SCHEMA(); ENDSEC; DATA; ENDSEC; END-ISO-10303-21;'")]
    [InlineData("/* ISO-10303-21; HEADER; FILE_DESCRIPTION(); FILE_NAME(); FILE_SCHEMA(); ENDSEC; DATA; ENDSEC; END-ISO-10303-21; */")]
    [InlineData("ISO-10303-21; HEADER; FILE_DESCRIPTION(); FILE_NAME(); OTHER(); ENDSEC; DATA; ENDSEC; END-ISO-10303-21;")]
    [InlineData("ISO-10303-21; HEADER; 'FILE_DESCRIPTION(); FILE_NAME(); FILE_SCHEMA();'; ENDSEC; DATA; ENDSEC; END-ISO-10303-21;")]
    [InlineData(Header + Footer)]
    [InlineData(Header + "DATA; #1=PRODUCT(); #2=CARTESIAN_POINT('',(1.,2.,3.)); ENDSEC;")]
    [InlineData(Header + "DATA; #1=PRODUCT(); #2=PRODUCT('unterminated); ENDSEC;" + Footer)]
    [InlineData(Header + "DATA; #1=PRODUCT(); #2=BINARY_VALUE(\"0ABCD); ENDSEC;" + Footer)]
    [InlineData(Header + "DATA; #1=PRODUCT(); /* unterminated ENDSEC;" + Footer)]
    [InlineData(Header + "DATA; #1=PRODUCT(); #2=CARTESIAN_POINT('',(1.,2.,3.); ENDSEC;" + Footer)]
    [InlineData(Header + "DATA; #1=PRODUCT(); #2=CARTESIAN_POINT('',(1.,2.,3.))); ENDSEC;" + Footer)]
    [InlineData(Header + "DATA; #1=PRODUCT(); #2=PRODUCT() ENDSEC;" + Footer)]
    [InlineData(Header + "DATA; #1=PRODUCT();" + Footer)]
    [InlineData(Header + "DATA; #1=PRODUCT(); ENDSEC; END-ISO-10303-21")]
    [InlineData(Header + "DATA; #1=PRODUCT(); ENDSEC;" + Footer + " DATA;")]
    public async Task UnrecognizedSourceReturnsZeroCounts(string source)
    {
        if (!OperatingSystem.IsWindows()) return;

        var bytes = Encoding.UTF8.GetBytes(source);
        var path = await WriteSource(bytes);
        using var document = JsonDocument.Parse(await StepTools.InspectStepSource(path));

        AssertSource(document.RootElement, bytes, "STEP_FIXTURE_REQUIRED");
        AssertPart21(document.RootElement, "unrecognized", 0, 0, 0, 0);
    }

    [Theory]
    [InlineData(4998, "STEP_FIXTURE_REQUIRED")]
    [InlineData(4999, "STEP_TOO_LARGE")]
    public async Task StructuralInspectionContinuesAboveImportLimit(int size, string blocker)
    {
        if (!OperatingSystem.IsWindows()) return;

        var source = Header + "DATA; #1=PRODUCT(); ENDSEC;" + Footer;
        var bytes = Encoding.ASCII.GetBytes(source.PadRight(size));
        var path = await WriteSource(bytes);
        using var document = JsonDocument.Parse(await StepTools.InspectStepSource(path));

        AssertSource(document.RootElement, bytes, blocker);
        AssertPart21(document.RootElement, "recognized", 1, 1, 1, 0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative.step")]
    [InlineData(@"\models\input.step")]
    [InlineData(@"\\host\share\input.step")]
    [InlineData(@"\\?\C:\input.step")]
    [InlineData("C:/models/../input.step")]
    [InlineData("C:/models/input.step.txt")]
    [InlineData("C:/models/input.step:stream.step")]
    public Task RejectsInvalidPaths(string path) => Reject(path, "STEP_PATH");

    [Fact]
    public async Task HonorsCancellationBeforePathValidation()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StepTools.InspectStepSource("relative.step", new CancellationToken(true)));
    }

    [Fact]
    public async Task ReportsMissingFileAndMissingParent()
    {
        if (!OperatingSystem.IsWindows()) return;

        await Reject(Path.Combine(folder.FullName, "private-missing.step"), "STEP_NOT_FOUND");
        await Reject(Path.Combine(folder.FullName, "private-missing", "input.step"), "STEP_NOT_FOUND");
    }

    [Fact]
    public async Task RejectsDirectoriesAndHardLinks()
    {
        if (!OperatingSystem.IsWindows()) return;

        var directory = folder.CreateSubdirectory("private-directory.step");
        await Reject(directory.FullName, "STEP_PATH");

        var path = await WriteSource(Encoding.UTF8.GetBytes(Header + "DATA; ENDSEC;" + Footer));
        var link = Path.Combine(folder.FullName, "private-link.step");
        Assert.True(CreateHardLink(link, path, IntPtr.Zero), "Could not create a hard link in the test directory.");
        await Reject(link, "STEP_PATH");
        await Reject(path, "STEP_PATH");
    }

    [Fact]
    public async Task RejectsFileAboveSourceReadLimit()
    {
        if (!OperatingSystem.IsWindows()) return;

        var path = Path.Combine(folder.FullName, "private-oversized.step");
        using (var stream = File.Create(path))
            stream.SetLength(SourceLimit + 1L);
        await Reject(path, "STEP_TOO_LARGE");
    }

    private static void AssertSource(JsonElement root, byte[] bytes, string blocker)
    {
        Assert.Equal("mm.step-source/1", root.GetProperty("schema").GetString());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), root.GetProperty("sourceSha256").GetString());
        Assert.Equal(bytes.LongLength, root.GetProperty("size").GetInt64());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("profile").ValueKind);
        Assert.False(root.GetProperty("importSupported").GetBoolean());
        Assert.Equal(blocker, root.GetProperty("importBlocker").GetString());
        Assert.Equal("unknown", root.GetProperty("units").GetString());
        Assert.False(root.GetProperty("converterRun").GetBoolean());
    }

    private static void AssertPart21(JsonElement root, string status, int sections, int entities, int products,
                                    int assemblyUsages)
    {
        var part21 = root.GetProperty("part21");
        Assert.Equal(status, part21.GetProperty("status").GetString());
        Assert.Equal(sections, part21.GetProperty("dataSections").GetInt32());
        Assert.Equal(entities, part21.GetProperty("entityRecords").GetInt32());
        Assert.Equal(products, part21.GetProperty("productRecords").GetInt32());
        Assert.Equal(assemblyUsages, part21.GetProperty("assemblyUsageRecords").GetInt32());
    }

    private async Task<string> WriteSource(byte[] bytes, string name = "input.step")
    {
        var path = Path.Combine(folder.FullName, name);
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    private static async Task Reject(string path, string code)
    {
        var error = await Assert.ThrowsAsync<McpException>(() => StepTools.InspectStepSource(path));
        Assert.Equal(code, error.Message);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string target, IntPtr securityAttributes);

    public void Dispose() => folder.Delete(recursive: true);
}
