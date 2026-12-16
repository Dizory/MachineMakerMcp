using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicAutomaticLinkedEditorTests
{
    [Fact]
    public async Task WritesStandaloneRecoveryProjectForEditorReadyBindings()
    {
        var source = JsonSerializer.Deserialize<JsonElement>("""
            {"name":"Fixture","nodes":[{"id":"Base","kind":"base"},
             {"id":"Fixture","kind":"fixed","parent":"Base","origin":[2,0,0]}]}
            """);
        using var baseline = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(source, editorReady: true));
        Assert.False(baseline.RootElement.TryGetProperty("linkedEditorRoundTrip", out _));
        var template = new { path = PathOf(baseline.RootElement), sha256 = HashOf(baseline.RootElement) };
        var definition = JsonSerializer.SerializeToElement(new
        {
            name = "Linked", template, images = new { },
            edits = new[] { new { op = "bindValue", path = "Schema/Fixture/Matrix/T1", value = new { formula = "x * 2" } } }
        });
        using var generated = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(definition,
            editorReady: true, createArchive: true));
        var draft = generated.RootElement;
        var project = draft.GetProperty("linkedEditorRoundTrip");
        string manifest = project.GetProperty("projectPath").GetString()!;
        string projectHash = project.GetProperty("projectSha256").GetString()!;
        Assert.Equal(projectHash, OsdTools.Hash(await File.ReadAllBytesAsync(manifest)));
        Assert.NotEqual(Path.GetDirectoryName(PathOf(draft)), Path.GetDirectoryName(manifest));
        Assert.Equal(HashOf(draft), OsdTools.Hash(await File.ReadAllBytesAsync(Path.Combine(Path.GetDirectoryName(manifest)!, "source.xml"))));
        using (var zip = ZipFile.OpenRead(draft.GetProperty("archive").GetProperty("path").GetString()!))
            Assert.EndsWith(".xml", Assert.Single(zip.Entries).FullName);
        string editedPath = Path.Combine(Path.GetDirectoryName(PathOf(draft))!, "edited.xml");
        var edited = XDocument.Load(PathOf(draft));
        edited.DescendantNodes().OfType<XComment>().Remove();
        edited.Root!.Elements().Where(e => (string?)e.Attribute("ID") == SchemeDigest.Id).Remove();
        byte[] bytes = SchemeDigest.SerializeNew(edited);
        await File.WriteAllBytesAsync(editedPath, bytes);
        using var restored = JsonDocument.Parse(await OsdTools.RestoreLinkedEditorRoundtrip(
            manifest, projectHash, editedPath, OsdTools.Hash(bytes)));
        Assert.True(restored.RootElement.GetProperty("draft").TryGetProperty("linkedEditorRoundTrip", out var next));
        Assert.NotEqual(manifest, next.GetProperty("projectPath").GetString());
    }

    private static string PathOf(JsonElement result) => result.GetProperty("path").GetString()!;
    private static string HashOf(JsonElement result) => result.GetProperty("sourceSha256").GetString()!;
}
