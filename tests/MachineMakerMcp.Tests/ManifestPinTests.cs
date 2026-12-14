using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class ManifestPinTests
{
    private const string Manifest = """
        {"schema":"mm.assembly/1","units":"mm","nodes":[
          {"id":"","parent":null,"name":"Деталь","model":"part.osd"}],
         "models":[{"path":"part.osd","sha256":null,"ch":"not_requested"}],"diagnostics":[]}
        """;

    private const string Layout = """
        {"nodes":[{"id":"Base","parent":null},{"id":"X","parent":"Y"},
                  {"id":"Y","parent":"Base"},{"id":"Z","parent":"Base"}],
         "bindings":[{"nodeId":"","target":"X"}]}
        """;

    private static JsonElement Plan(string field = "") =>
        JsonSerializer.Deserialize<JsonElement>(Layout.Insert(1, field));

    private static string Pin(string digest) => $"\"manifestSha256\":\"{digest}\",";

    [Fact]
    public async Task ComparesExactBytesWithoutChangingPreview()
    {
        var folder = Directory.CreateTempSubdirectory("mm-pin-");
        try
        {
            string path = Path.Combine(folder.FullName, "test.mm.json");
            string lf = Manifest.ReplaceLineEndings("\n");
            byte[] original = Encoding.UTF8.GetBytes(lf);
            string pin = Pin(Convert.ToHexStringLower(SHA256.HashData(original)));
            string? expected = null;
            foreach (var text in new[] { lf, "\uFEFF" + lf, lf.ReplaceLineEndings("\r\n"), lf + " " })
            {
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                await File.WriteAllBytesAsync(path, bytes);
                expected ??= await AssemblyTools.PreviewMachineLayout(path, Plan(), default);
                var actual = Plan(Pin(Convert.ToHexStringLower(SHA256.HashData(bytes))));
                Assert.Equal(expected, await AssemblyTools.PreviewMachineLayout(path, actual, default));
                if (text == lf) continue;
                var error = await Assert.ThrowsAsync<McpException>(() =>
                    AssemblyTools.PreviewMachineLayout(path, Plan(pin), default));
                Assert.Equal("LAYOUT_MANIFEST_MISMATCH", error.Message);
            }
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task MalformedAndDuplicatePinsFailClosed()
    {
        var folder = Directory.CreateTempSubdirectory("mm-pin-");
        try
        {
            string path = Path.Combine(folder.FullName, "test.mm.json");
            await File.WriteAllTextAsync(path, Manifest);
            var zero = new string('0', 64);
            foreach (var field in new[] { Pin(zero) + Pin(zero), Pin(zero[..63]), Pin(zero + "0"),
                Pin(new string('F', 64)), Pin(zero[..63] + "g"), Pin(zero + "\\n"),
                "\"manifestSha256\":null,", "\"manifestSha256\":false,", "\"manifestSha256\":{}," })
            {
                var error = await Assert.ThrowsAsync<McpException>(() =>
                    AssemblyTools.PreviewMachineLayout(path, Plan(field), default));
                Assert.Equal("LAYOUT_FORMAT", error.Message);
            }
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task StalePinPrecedesBindingsPosesAndMissingImages()
    {
        var folder = Directory.CreateTempSubdirectory("mm-pin-");
        try
        {
            string path = Path.Combine(folder.FullName, "test.mm.json");
            await File.WriteAllTextAsync(path, Manifest);
            var invalid = JsonSerializer.SerializeToElement(new { });
            var stale = JsonSerializer.SerializeToElement(new { manifestSha256 = new string('0', 64), bindings = 1 });
            var layout = Plan(Pin(new string('0', 64)));
            foreach (var call in new Func<Task<string>>[]
            {
                () => AssemblyTools.PreviewMachineLayout(path, stale, default),
                () => AssemblyTools.InspectMachineLayout(path, layout, default),
                () => AssemblyTools.PreviewMachinePlacements(path, layout, invalid, default),
                () => AssemblyTools.LocalizeMillingPoses(path, layout, invalid, default),
                () => AssemblyTools.LocalizeAssemblyPoses(path, layout, invalid, invalid, default),
                () => AssemblyTools.CheckMillingExport(path, layout, invalid, default, referencePoints: invalid),
                () => AssemblyTools.CheckMillingExport(path, layout, invalid, default)
            })
            {
                var error = await Assert.ThrowsAsync<McpException>(call);
                Assert.Equal("LAYOUT_MANIFEST_MISMATCH", error.Message);
            }
        }
        finally { folder.Delete(true); }
    }
}
