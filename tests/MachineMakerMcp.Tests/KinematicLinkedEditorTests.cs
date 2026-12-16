using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicLinkedEditorTests
{
    [Fact]
    public async Task RebuildsBindingsAndBranchAfterEditorDropsCommentsAndRejectsConflicts()
    {
        var sourceInput = JsonNode.Parse("""
            {"name":"Fixture","nodes":[{"id":"Base","kind":"base"},
            {"id":"Fixture","parent":"Base","kind":"fixed","origin":[2,0,0]},
            {"id":"Tip","parent":"Fixture","kind":"fixed","origin":[2,0,0]},
            {"id":"FixtureReference","parent":"Base","kind":"fixed","origin":[5,0,0]}]}
            """)!;
        var mesh = new KinematicSolidMesh();
        mesh.Box([0, 0, 0], [20, 10, 5]);
        byte[] geometry = mesh.Encode([.2, .5, .8], default);
        string geometryPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".osd");
        await File.WriteAllBytesAsync(geometryPath, geometry);
        sourceInput["nodes"]![2]!["image"] = JsonSerializer.SerializeToNode(new
            { path = geometryPath, sha256 = OsdTools.Hash(geometry) });
        using var source = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(JsonSerializer.SerializeToElement(sourceInput)));
        var template = new { path = PathOf(source.RootElement), sha256 = HashOf(source.RootElement) };
        var edits = new object[]
        {
            new { op = "linkedBranchCopies", id = "Fixture", count = 2 },
            new { op = "bindValue", path = "Schema/Fixture/Tip/Matrix/T1", value = new { formula = "[Schema/FixtureReference/Matrix/T1] * 2" } }
        };
        using var linked = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(JsonSerializer.SerializeToElement(
            new { name = "Linked", template, edits, images = new { Tip = new { path = geometryPath, sha256 = OsdTools.Hash(geometry) } } }),
            generateCh: true, editorReady: true));
        using var project = JsonDocument.Parse(await OsdTools.PrepareLinkedEditorRoundtrip(
            PathOf(linked.RootElement), HashOf(linked.RootElement)));
        var edited = XDocument.Load(PathOf(linked.RootElement));
        edited.DescendantNodes().OfType<XComment>().Remove();
        edited.Root!.Elements().Where(e => (string?)e.Attribute("ID") == SchemeDigest.Id).Remove();
        Field(edited, "FixtureReference").SetAttributeValue("DefaultValue", "8");
        Field(edited, "Tip").SetAttributeValue("DefaultValue", "10.0");
        string path = Path.Combine(Path.GetDirectoryName(PathOf(linked.RootElement))!, "edited.xml");
        async Task<string> Restore()
        {
            var bytes = SchemeDigest.SerializeNew(edited);
            await File.WriteAllBytesAsync(path, bytes);
            return await OsdTools.RestoreLinkedEditorRoundtrip(
                project.RootElement.GetProperty("projectPath").GetString()!,
                project.RootElement.GetProperty("projectSha256").GetString()!, path, OsdTools.Hash(bytes));
        }

        using var restored = JsonDocument.Parse(await Restore());
        var draft = restored.RootElement.GetProperty("draft");
        var rebuilt = XDocument.Load(PathOf(draft));
        Assert.Equal(2, rebuilt.DescendantNodes().OfType<XComment>().Count(c => c.Value.StartsWith("MachineMakerMcp.")));
        Assert.Equal("16", (string?)Field(rebuilt, "Tip").Attribute("DefaultValue"));
        Assert.Equal("16", (string?)Field(rebuilt, "Tip_1").Attribute("DefaultValue"));
        Assert.Equal("16", (string?)Field(rebuilt, "Tip_2").Attribute("DefaultValue"));
        Assert.Equal(3, draft.GetProperty("hulls").GetArrayLength());
        using var reopened = JsonDocument.Parse(await OsdTools.ReopenKinematicDraft(PathOf(draft), HashOf(draft)));
        Assert.True(reopened.RootElement.TryGetProperty("draftArguments", out _));

        Field(edited, "Tip").SetAttributeValue("DefaultValue", "11");
        Assert.Contains("BOUND_VALUE_CONFLICT", (await Assert.ThrowsAsync<McpException>(Restore)).Message);
        Field(edited, "Tip").SetAttributeValue("DefaultValue", "10");
        Node(edited, "Fixture_1").SetAttributeValue("Caption", "manual edit");
        Assert.Contains("COPY_CONFLICT", (await Assert.ThrowsAsync<McpException>(Restore)).Message);
    }

    private static XElement Node(XDocument doc, string id) =>
        doc.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == id);
    private static XElement Field(XDocument doc, string id) =>
        Node(doc, id).Element("Matrix")!.Elements().Single(e => (string?)e.Attribute("ID") == "T1");
    private static string PathOf(JsonElement result) => result.GetProperty("path").GetString()!;
    private static string HashOf(JsonElement result) => result.GetProperty("sourceSha256").GetString()!;
}
