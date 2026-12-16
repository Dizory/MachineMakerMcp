using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicRebuildChTests
{
    [Fact]
    public async Task RebuildsFromOsdWithoutReadingMismatchedEditorHull()
    {
        var mesh = new KinematicSolidMesh();
        mesh.Box([0, 0, 0], [20, 10, 5]);
        var model = mesh.Encode([.2, .5, .8], default);
        string modelPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".osd");
        await File.WriteAllBytesAsync(modelPath, model);
        var definition = JsonSerializer.SerializeToElement(new
        {
            name = "Fixture",
            nodes = new[] { new { id = "Base", kind = "base", image = new { path = modelPath, sha256 = OsdTools.Hash(model) } } }
        });
        using var source = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(definition, editorReady: true));
        string original = source.RootElement.GetProperty("path").GetString()!;
        string editedPath = Path.Combine(Path.GetDirectoryName(original)!, "editor-save.xml");
        var edited = XDocument.Load(original);
        edited.Root!.Elements().Where(e => (string?)e.Attribute("ID") == SchemeDigest.Id).Remove();
        var link = edited.Descendants("ImageFile").Single();
        const string editorHull = @"Images\m1-0010.ch";
        link.SetAttributeValue("CHFileName", editorHull);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(original)!, editorHull)));

        async Task<string> SaveSource()
        {
            var data = SchemeDigest.SerializeNew(edited);
            await File.WriteAllBytesAsync(editedPath, data);
            return OsdTools.Hash(data);
        }

        string hash = await SaveSource();
        var reuse = await Assert.ThrowsAsync<McpException>(() => OsdTools.ReopenKinematicDraft(editedPath, hash));
        Assert.Contains("KINEMATIC_TEMPLATE_HULL_MISMATCH", reuse.Message);
        using var opened = JsonDocument.Parse(await OsdTools.ReopenKinematicDraft(editedPath, hash, rebuildCh: true));
        var args = opened.RootElement.GetProperty("draftArguments");
        Assert.True(args.GetProperty("generateCh").GetBoolean());
        Assert.False(args.GetProperty("definition").TryGetProperty("hulls", out _));
        using var saved = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(args.GetProperty("definition"),
            generateCh: true, editorReady: true));
        Assert.Single(saved.RootElement.GetProperty("hulls").EnumerateArray());
        var rebuilt = XDocument.Load(saved.RootElement.GetProperty("path").GetString()!);
        var image = rebuilt.Descendants("ImageFile").Single();
        Assert.Equal(Path.ChangeExtension((string?)image.Attribute("DefaultValue"), ".ch"), (string?)image.Attribute("CHFileName"));

        link.SetAttributeValue("CHFileName", @"..\m1-0010.ch");
        string unsafeHash = await SaveSource();
        var badPath = await Assert.ThrowsAsync<McpException>(() => OsdTools.ReopenKinematicDraft(editedPath, unsafeHash, rebuildCh: true));
        Assert.Contains("KINEMATIC_EDITOR_IMAGE_LINK", badPath.Message);
    }
}
