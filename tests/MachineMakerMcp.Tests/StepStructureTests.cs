using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MachineMakerMcp.Tests;

public sealed class StepStructureTests : IDisposable
{
    private const string Header = """
        ISO-10303-21;
        HEADER;
        FILE_DESCRIPTION(('private-description'),'2;1');
        FILE_NAME('private-source-name','2026-01-01T00:00:00',('private-author'),(''),'','','');
        FILE_SCHEMA(('CONFIG_CONTROL_DESIGN'));
        ENDSEC;
        DATA;
        #2=PRODUCT_DEFINITION_FORMATION('','',#4);
        #3=PRODUCT_DEFINITION_CONTEXT('',#4,'');
        #4=PRODUCT('','','',());
        """;
    private const string Footer = "ENDSEC; END-ISO-10303-21;";
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-step-structure-");

    [Fact]
    public void ResolvesForwardReferencesAcrossDataSectionsInFileOrder()
    {
        var records = Definition(10) + Usage(90, 10, 11) + "ENDSEC; DATA;" + Definition(11) + Usage(20, 10, 11);
        var bytes = Encoding.UTF8.GetBytes(Header + records + Footer);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        using var document = JsonDocument.Parse(StepPart21.Parse(bytes, default).Serialize(digest, default));
        Assert.Collection(document.RootElement.GetProperty("occurrences").EnumerateArray(),
            item => AssertOccurrence(item, 10, false),
            item => AssertOccurrence(item, 11, true, 90),
            item => AssertOccurrence(item, 11, true, 20));
    }

    [Fact]
    public async Task RechecksTheSamePathAndRecoversOverStdio()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var entry = Environment.GetEnvironmentVariable("MM_TEST_SERVER") ?? typeof(StepTools).Assembly.Location;
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Name = "STEP structure tests", Command = "dotnet", Arguments = [entry]
        }), cancellationToken: limit.Token);
        var tools = await client.ListToolsAsync(cancellationToken: limit.Token);
        var tool = tools.Single(t => t.Name == "inspect_step_structure").ProtocolTool;
        Assert.True(tool.Annotations?.ReadOnlyHint);
        Assert.Equal(["path", "sourceSha256"],
            tool.InputSchema.GetProperty("required").EnumerateArray().Select(p => p.GetString()!).Order().ToArray());

        var definitions = Definition(10) + "ENDSEC; DATA;" + Definition(11);
        var valid = definitions + Usage(20, 10, 11);
        var (path, original) = await WriteSource(valid);
        async Task<string> Inspect(string digest, string? error = null)
        {
            var result = await client.CallToolAsync(tool.Name,
                new Dictionary<string, object?> { ["path"] = path, ["sourceSha256"] = digest },
                cancellationToken: limit.Token);
            var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text!;
            Assert.DoesNotContain("private-", text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(error != null, result.IsError == true);
            if (error != null)
            {
                Assert.Contains(error, text);
                Assert.DoesNotContain("occurrences", text);
            }
            return text;
        }

        await Inspect("bad", "STEP_DIGEST_FORMAT");
        if (!OperatingSystem.IsWindows())
        {
            // LocalSnapshot accepts Windows paths only. Check the session without bypassing it.
            await Inspect(original, "STEP_PATH");
            Assert.Contains(await client.ListToolsAsync(cancellationToken: limit.Token), t => t.Name == tool.Name);
            return;
        }

        var source = await client.CallToolAsync("inspect_step_source",
            new Dictionary<string, object?> { ["path"] = path }, cancellationToken: limit.Token);
        Assert.False(source.IsError == true);
        using var snapshot = JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(source.Content)).Text!);
        Assert.Equal(original, snapshot.RootElement.GetProperty("sourceSha256").GetString());

        // Same path and byte count, but the child now points to a missing definition.
        var (_, changed) = await WriteSource(definitions + Usage(20, 10, 12));
        await Inspect(original, "STEP_DIGEST_MISMATCH");
        await Inspect(changed, "STEP_STRUCTURE_REFERENCE");
        await WriteSource(valid);
        using var document = JsonDocument.Parse(await Inspect(original));
        var root = document.RootElement;
        Assert.Equal("mm.step-structure/1", root.GetProperty("schema").GetString());
        Assert.Equal(original, root.GetProperty("sourceSha256").GetString());
        Assert.False(root.GetProperty("converterRun").GetBoolean());
        Assert.False(root.GetProperty("geometryChecked").GetBoolean());
        Assert.Collection(root.GetProperty("occurrences").EnumerateArray(),
            item => AssertOccurrence(item, 10, false), item => AssertOccurrence(item, 11, true, 20));
    }

    [Fact]
    public async Task ExpandsSharedDefinitionsInDepthFirstInputOrder()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, digest) = await WriteSource("""
            /* #77=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#40,#404,$); */
            #90=NEXT_ASSEMBLY_USAGE_OCCURRENCE('private-label''s ; #99=PRODUCT_DEFINITION();','',$,#40,#11,$);
            #80=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#40,#12,$);
            #70=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#12,#13,$);
            #60=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#11,#13,$);
            #50=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#13,#14,$);
            #14=PRODUCT_DEFINITION('','',#2,#3);
            #13=PRODUCT_DEFINITION('',$,#2,#3);
            #12=PRODUCT_DEFINITION('','',#2,#3);
            #11=PRODUCT_DEFINITION('','',#2,#3);
            #40=PRODUCT_DEFINITION('','',#2,#3);
            """);

        var result = await StepTools.InspectStepStructure(path, digest);
        using var document = JsonDocument.Parse(result);
        var root = document.RootElement;
        Assert.Equal("mm.step-structure/1", root.GetProperty("schema").GetString());
        Assert.Equal(digest, root.GetProperty("sourceSha256").GetString());
        Assert.Equal(40, root.GetProperty("rootDefinitionId").GetInt32());
        Assert.Equal(5, root.GetProperty("definitionCount").GetInt32());
        Assert.Equal(5, root.GetProperty("usageCount").GetInt32());
        Assert.Equal(2, root.GetProperty("leafCount").GetInt32());
        Assert.Equal("unknown", root.GetProperty("units").GetString());
        Assert.False(root.GetProperty("converterRun").GetBoolean());
        Assert.False(root.GetProperty("geometryChecked").GetBoolean());
        Assert.DoesNotContain("private-", result, StringComparison.OrdinalIgnoreCase);
        Assert.Collection(root.GetProperty("occurrences").EnumerateArray(),
            item => AssertOccurrence(item, 40, false),
            item => AssertOccurrence(item, 11, false, 90),
            item => AssertOccurrence(item, 13, false, 90, 60),
            item => AssertOccurrence(item, 14, true, 90, 60, 50),
            item => AssertOccurrence(item, 12, false, 80),
            item => AssertOccurrence(item, 13, false, 80, 70),
            item => AssertOccurrence(item, 14, true, 80, 70, 50));
    }

    [Fact]
    public async Task ReportsOneDefinitionAsTheRootAndOnlyLeaf()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, digest) = await WriteSource(Definition(int.MaxValue));
        using var document = JsonDocument.Parse(await StepTools.InspectStepStructure(path, digest));
        var root = document.RootElement;
        Assert.Equal(int.MaxValue, root.GetProperty("rootDefinitionId").GetInt32());
        Assert.Equal(1, root.GetProperty("definitionCount").GetInt32());
        Assert.Equal(0, root.GetProperty("usageCount").GetInt32());
        Assert.Equal(1, root.GetProperty("leafCount").GetInt32());
        AssertOccurrence(Assert.Single(root.GetProperty("occurrences").EnumerateArray()), int.MaxValue, true);
    }

    [Theory]
    [InlineData("", "STEP_DIGEST_FORMAT")]
    [InlineData("1234", "STEP_DIGEST_FORMAT")]
    [InlineData("z000000000000000000000000000000000000000000000000000000000000000", "STEP_DIGEST_FORMAT")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000", "STEP_DIGEST_MISMATCH")]
    public async Task ValidatesSourceDigest(string suppliedDigest, string code)
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, _) = await WriteSource(Definition(10));
        await Reject(path, suppliedDigest, code);
    }

    [Theory]
    [InlineData("#0=PRODUCT_DEFINITION('','',#2,#3);", "STEP_STRUCTURE_FORMAT")]
    [InlineData("#2147483648=PRODUCT_DEFINITION('','',#2,#3);", "STEP_STRUCTURE_FORMAT")]
    [InlineData("#10=PRODUCT_DEFINITION('','',#2,#3,'extra');", "STEP_STRUCTURE_FORMAT")]
    [InlineData("#20=(NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#10,#11,$) PRODUCT('','','',()));", "STEP_STRUCTURE_FORMAT")]
    [InlineData("#20=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#10,11,$);", "STEP_STRUCTURE_FORMAT")]
    [InlineData("#20=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#10,#0,$);", "STEP_STRUCTURE_FORMAT")]
    [InlineData("#20=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#10,#11);", "STEP_STRUCTURE_FORMAT")]
    [InlineData("#20=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#10,#11,$,'extra');", "STEP_STRUCTURE_FORMAT")]
    [InlineData("#20=NEXT_ASSEMBLY_USAGE_OCCURRENCE('unterminated);", "STEP_STRUCTURE_FORMAT")]
    [InlineData("#2=PRODUCT('','','',());", "STEP_STRUCTURE_DUPLICATE")]
    [InlineData("#02=PRODUCT('','','',());", "STEP_STRUCTURE_DUPLICATE")]
    [InlineData("#10=PRODUCT_DEFINITION('','',#3,#2);", "STEP_STRUCTURE_REFERENCE")]
    [InlineData("#10=PRODUCT_DEFINITION('','',#2,#999);", "STEP_STRUCTURE_REFERENCE")]
    [InlineData("#10=PRODUCT_DEFINITION('','',#2,#3);#20=ASSEMBLY_COMPONENT_USAGE('','','',#10,#10,$);", "STEP_STRUCTURE_FORMAT")]
    [InlineData("#10=PRODUCT_DEFINITION('','',#2,#3);#20=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',(#10),#10,$);", "STEP_STRUCTURE_FORMAT")]
    [InlineData("#10=PRODUCT_DEFINITION('','',#2,#3);#20=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#10 #11,#10,$);", "STEP_STRUCTURE_FORMAT")]
    [InlineData("#10=PRODUCT_DEFINITION('','',#2,#3); #10=PRODUCT_DEFINITION('','',#2,#3);", "STEP_STRUCTURE_DUPLICATE")]
    [InlineData("#10=PRODUCT_DEFINITION('','',#2,#3); #20=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#10,#4,$);", "STEP_STRUCTURE_REFERENCE")]
    [InlineData("#10=PRODUCT_DEFINITION('','',#2,#3); #20=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#99,#10,$);", "STEP_STRUCTURE_REFERENCE")]
    [InlineData("", "STEP_STRUCTURE_ROOT")]
    [InlineData("#10=PRODUCT_DEFINITION('','',#2,#3); #11=PRODUCT_DEFINITION('','',#2,#3);", "STEP_STRUCTURE_ROOT")]
    [InlineData("#10=PRODUCT_DEFINITION('','',#2,#3); ENDSEC; DATA; #010=PRODUCT('','','',());", "STEP_STRUCTURE_DUPLICATE")]
    [InlineData("#10=PRODUCT_DEFINITION('','',#2,#3); ENDSEC; DATA; #20=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#10,#99,$);", "STEP_STRUCTURE_REFERENCE")]
    [InlineData("#10=PRODUCT_DEFINITION('','',#2,#3); ENDSEC; DATA; #20=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#10,#10,$);", "STEP_STRUCTURE_CYCLE")]
    public async Task RejectsInvalidStructure(string records, string code)
    {
        // Check the parser even where the Windows file reader is unavailable.
        var bytes = Encoding.UTF8.GetBytes(Header + records + Footer);
        var error = Assert.Throws<McpException>(() => StepPart21.Parse(bytes, default).Expand(default));
        Assert.Equal(code, error.Message);
        if (!OperatingSystem.IsWindows()) return;

        var (path, digest) = await WriteSource(records);
        await Reject(path, digest, code);
    }

    [Theory]
    [InlineData(false, false, "STEP_STRUCTURE_CYCLE")]
    [InlineData(true, false, "STEP_STRUCTURE_CYCLE")]
    [InlineData(true, true, "STEP_STRUCTURE_REFERENCE")]
    public async Task ValidatesReferencesThenCyclesBeforeChoosingRoot(
        bool addDisconnectedRoots, bool addMissingReference, string code)
    {
        if (!OperatingSystem.IsWindows()) return;

        var records = Definition(10) + Definition(11) + Usage(20, 10, 11) + Usage(21, 11, 10);
        if (addDisconnectedRoots)
            records += Definition(12) + Definition(13);
        if (addMissingReference)
            records += Usage(22, 12, 99);

        var (path, digest) = await WriteSource(records);
        await Reject(path, digest, code);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(33)]
    public async Task LimitsDepthByNumberOfEdges(int edges)
    {
        if (!OperatingSystem.IsWindows()) return;

        var records = new StringBuilder(Definition(10));
        for (var edge = 0; edge < edges; edge++)
        {
            records.Append(Definition(11 + edge));
            records.Append(Usage(100 + edge, 10 + edge, 11 + edge));
        }

        var (path, digest) = await WriteSource(records.ToString());
        if (edges > 32)
        {
            await Reject(path, digest, "STEP_STRUCTURE_LIMIT");
            return;
        }

        using var document = JsonDocument.Parse(await StepTools.InspectStepStructure(path, digest));
        var occurrences = document.RootElement.GetProperty("occurrences");
        Assert.Equal(33, occurrences.GetArrayLength());
        AssertOccurrence(occurrences[32], 42, true, Enumerable.Range(100, 32).ToArray());
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(4097)]
    public async Task LimitsDefinitions(int count)
    {
        if (!OperatingSystem.IsWindows()) return;

        var records = new StringBuilder(Definition(10));
        for (var index = 1; index < count; index++)
        {
            records.Append(Definition(10 + index));
            records.Append(Usage(10000 + index, 10, 10 + index));
        }

        var (path, digest) = await WriteSource(records.ToString());
        if (count > 4096)
        {
            await Reject(path, digest, "STEP_STRUCTURE_LIMIT");
            return;
        }

        using var document = JsonDocument.Parse(await StepTools.InspectStepStructure(path, digest));
        var root = document.RootElement;
        Assert.Equal(count, root.GetProperty("definitionCount").GetInt32());
        Assert.Equal(count - 1, root.GetProperty("usageCount").GetInt32());
        Assert.Equal(count, root.GetProperty("occurrences").GetArrayLength());
    }

    [Fact]
    public async Task RejectsMoreThan4096UsageRecords()
    {
        if (!OperatingSystem.IsWindows()) return;

        var records = new StringBuilder(Definition(10) + Definition(11));
        for (var index = 0; index < 4097; index++)
            records.Append(Usage(100 + index, 10, 11));

        var (path, digest) = await WriteSource(records.ToString());
        await Reject(path, digest, "STEP_STRUCTURE_LIMIT");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LimitsExpandedOccurrencesIncludingRoot(bool addExtraLeaf)
    {
        if (!OperatingSystem.IsWindows()) return;

        var records = new StringBuilder(Definition(10) + Definition(11) + Usage(100, 10, 11));
        for (var level = 0; level < 11; level++)
        {
            var parent = 11 + level;
            records.Append(Definition(parent + 1));
            records.Append(Usage(101 + 2 * level, parent, parent + 1));
            records.Append(Usage(102 + 2 * level, parent, parent + 1));
        }

        if (addExtraLeaf)
            records.Append(Usage(123, 10, 22));

        var (path, digest) = await WriteSource(records.ToString());
        if (addExtraLeaf)
        {
            await Reject(path, digest, "STEP_STRUCTURE_LIMIT");
            return;
        }

        using var document = JsonDocument.Parse(await StepTools.InspectStepStructure(path, digest));
        var root = document.RootElement;
        Assert.Equal(13, root.GetProperty("definitionCount").GetInt32());
        Assert.Equal(23, root.GetProperty("usageCount").GetInt32());
        Assert.Equal(2048, root.GetProperty("leafCount").GetInt32());
        Assert.Equal(4096, root.GetProperty("occurrences").GetArrayLength());
    }

    private static void AssertOccurrence(JsonElement item, int definitionId, bool leaf, params int[] path)
    {
        Assert.Equal(definitionId, item.GetProperty("definitionId").GetInt32());
        Assert.Equal(leaf, item.GetProperty("leaf").GetBoolean());
        Assert.Equal(path, item.GetProperty("path").EnumerateArray().Select(id => id.GetInt32()).ToArray());
    }

    private static string Definition(int id) => $"#{id}=PRODUCT_DEFINITION('','',#2,#3);";

    private static string Usage(int id, int parent, int child) =>
        $"#{id}=NEXT_ASSEMBLY_USAGE_OCCURRENCE('','','',#{parent},#{child},$);";

    private async Task<(string Path, string Digest)> WriteSource(string records)
    {
        var bytes = Encoding.UTF8.GetBytes(Header + records + Footer);
        var path = Path.Combine(folder.FullName, "private-input.step");
        await File.WriteAllBytesAsync(path, bytes);
        return (path, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static async Task Reject(string path, string digest, string code)
    {
        var error = await Assert.ThrowsAsync<McpException>(() => StepTools.InspectStepStructure(path, digest));
        Assert.Equal(code, error.Message);
    }

    public void Dispose() => folder.Delete(recursive: true);
}
