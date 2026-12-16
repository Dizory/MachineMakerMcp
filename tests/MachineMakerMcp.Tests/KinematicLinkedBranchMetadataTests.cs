using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicLinkedBranchMetadataTests
{
    [Fact]
    public async Task RebuildsEveryCopyFromLatestDonorAndRejectsAnOccupiedId()
    {
        using var source = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(Json("""
            {"name":"Fixture","nodes":[{"id":"Base","kind":"base"},
            {"id":"Fixture","parent":"Base","kind":"fixed"},
            {"id":"Reference","parent":"Base","kind":"fixed","origin":[5,0,0]},
            {"id":"Tip","parent":"Fixture","kind":"fixed","origin":[2,0,0]}]}
            """)));
        var template = new { path = source.RootElement.GetProperty("path").GetString(),
            sha256 = source.RootElement.GetProperty("sourceSha256").GetString() };
        var edits = new object[]
        {
            new { op = "linkedBranchCopies", id = "Fixture", count = 2 },
            new { op = "bindValue", path = "Schema/Fixture/Tip/Matrix/T1", value = new { formula = "[Schema/Reference/Matrix/T1] - 1" } }
        };
        var definition = JsonSerializer.SerializeToElement(new { name = "Linked", template, edits, images = new { } });
        using var draft = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(definition));
        var schema = XDocument.Load(draft.RootElement.GetProperty("path").GetString()!).Descendants("Schema").Single();
        foreach (string id in new[] { "Tip", "Tip_1", "Tip_2" })
        {
            var tip = schema.Descendants().Single(e => (string?)e.Attribute("ID") == id);
            Assert.Equal("4", (string?)tip.Element("Matrix")?.Elements().Single().Attribute("DefaultValue"));
        }

        var reopenedTemplate = new { path = draft.RootElement.GetProperty("path").GetString(),
            sha256 = draft.RootElement.GetProperty("sourceSha256").GetString() };
        var reopenedDefinition = JsonSerializer.SerializeToElement(new { name = "Reopened", template = reopenedTemplate,
            images = new { }, edits = new[] { new { op = "value", path = "Schema/Reference/Matrix/T1", value = 8 } } });
        using var reopened = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(reopenedDefinition));
        var rebuilt = XDocument.Load(reopened.RootElement.GetProperty("path").GetString()!).Descendants("Schema").Single();
        foreach (string id in new[] { "Tip", "Tip_1", "Tip_2" })
        {
            var tip = rebuilt.Descendants().Single(e => (string?)e.Attribute("ID") == id);
            Assert.Equal("7", (string?)tip.Element("Matrix")?.Elements().Single().Attribute("DefaultValue"));
        }

        var modified = rebuilt.Document!;
        modified.Descendants().Single(e => (string?)e.Attribute("ID") == "Tip_1")
            .SetAttributeValue("Caption", "manual conflict");
        string changedPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            modified.Save(changedPath);
            var modifiedInput = JsonSerializer.SerializeToElement(new
            {
                name = "Conflict", template = new { path = changedPath, sha256 = OsdTools.Hash(await File.ReadAllBytesAsync(changedPath)) },
                images = new { }
            });
            var error = await Assert.ThrowsAsync<McpException>(async () => await OsdTools.CreateKinematicDraft(modifiedInput));
            Assert.Contains("linked copy changed since export", error.Message);
        }
        finally
        {
            File.Delete(changedPath);
        }

        object conflict = new { op = "add", parent = "Schema", nodes = new[] { new { id = "Fixture_1", parent = "Base", kind = "fixed" } } };
        var invalid = JsonSerializer.SerializeToElement(new { name = "Linked", template,
            edits = edits.Append(conflict).ToArray(), images = new { } });
        await Assert.ThrowsAsync<McpException>(async () => await OsdTools.CreateKinematicDraft(invalid));
    }

    [Fact]
    public void ReadsEditorTypeChoicesAndFormulaWithoutMakingThemWritable()
    {
        var stock = XElement.Parse("""
            <SCCollection>
              <SCType ID="Choices" Type="Enumerated"><SCType ID="Fast" Type="None"/><SCType ID="Slow" Type="None"/></SCType>
              <SCType ID="Machine" Type="ComplexType">
                <SCType ID="Plan" Type="Choices" DefaultValue="Fast" EnumPresenter="CustomPlan"/>
                <SCType ID="Gain" Type="Double" DefaultValue="[Other]*2"/>
              </SCType>
            </SCCollection>
            """).Elements().Last();
        var rows = KinematicStandardProperties.Inspect(stock, [stock.Parent!], includeMetadata: true).ToDictionary(p => p.Path);
        Assert.Equal("CustomPlan", rows["Plan"].Editor!["EnumPresenter"]);
        Assert.Equal(new[] { "Choices", "Enumerated" }, rows["Plan"].TypeChain);
        Assert.Equal(new[] { "Fast", "Slow" }, rows["Plan"].DeclaredValues);
        Assert.Equal("[Other]*2", rows["Gain"].DeclaredDefault);
        Assert.Empty(KinematicStandardProperties.Inspect(stock, [stock.Parent!]));
    }

    [Fact]
    public void EditsStockStyleGroupAndEnumByIdWithAtomicValidation()
    {
        var stock = XElement.Parse("""
            <SCType ID="Machine" Type="ComplexType">
              <SCType ID="ControlData" Type="ComplexType">
                <SCType ID="SpatialArcs" Type="ComplexType" Compact="True">
                  <SCType ID="Supported" Type="Boolean" DefaultValue="False"/>
                  <SCType ID="MinDistance" Type="Double" DefaultValue="0.2" Visible="[Supported]"/>
                  <SCType ID="ReorientationMode" Type="Enumerated" DefaultValue="rmBaseCS" Visible="[Supported]">
                    <SCType ID="rmPath" Type="none"/>
                    <SCType ID="rmBaseCS" Type="none"/>
                    <SCType ID="Hidden" Type="none" Visible="False"/>
                  </SCType>
                  <SCType ID="Locked" Type="Double" ReadOnly="True" DefaultValue="2"/>
                </SCType>
              </SCType>
            </SCType>
            """);
        var catalog = KinematicStandardProperties.Inspect(stock, []);
        var machine = new XElement("SCType");
        void Apply(string members) => KinematicStandardProperties.Apply(machine,
            Json("[{\"path\":\"ControlData.SpatialArcs\",\"value\":{\"members\":" + members + "}}]"), catalog);

        Apply("""{"Supported":true,"MinDistance":0.5,"ReorientationMode":{"id":"rmPath"}}""");
        var values = machine.Element("ControlData")!.Element("SpatialArcs")!;
        Assert.Equal("0.5", (string?)values.Element("MinDistance")!.Attribute("DefaultValue"));
        Assert.Equal("rmPath", (string?)values.Element("ReorientationMode")!.Attribute("DefaultValue"));
        var prior = new XElement(machine);
        foreach (string invalid in new[]
        {
            """{"MinDistance":1,"ReorientationMode":{"id":"Hidden"}}""",
            """{"MinDistance":-1}""",
            """{"Locked":4}""",
            """{"ReorientationMode":{"id":"relative to path"}}"""
        })
        {
            Assert.Throws<McpException>(() => Apply(invalid));
            Assert.True(XNode.DeepEquals(prior, machine));
        }
    }

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
