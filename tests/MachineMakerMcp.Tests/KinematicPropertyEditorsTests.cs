using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicPropertyEditorsTests
{
    [Fact]
    public async Task AppliesPinnedLocalEditorSelectionsAndHonorsReadOnly()
    {
        using var created = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(Json("""
            {"name":"EditorCell","group":"Robot","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Rail","kind":"linear","parent":"Base","direction":[1,0,0],"address":"E1","min":-60,"max":100},
              {"id":"J1","kind":"rotary","parent":"Rail","direction":[0,0,1],"address":"A1","min":-180,"max":180}
            ]}
            """)));
        string folder = Path.GetDirectoryName(created.RootElement.GetProperty("path").GetString())!;
        string source = Path.Combine(folder, "property-source.xml");
        var doc = XDocument.Load(created.RootElement.GetProperty("path").GetString()!);
        var machine = doc.Root!.Elements("SCType").Single(e => e.Element("Schema") != null);
        machine.Add(new XElement("ControlData", new XElement("DefaultFlips",
            new XElement("Flip5x", new XAttribute("Type", "TMachineFlipType"), new XAttribute("DefaultValue", "False")))));
        async Task<string> SaveSource()
        {
            byte[] data = SchemeDigest.SerializeNew(doc);
            await File.WriteAllBytesAsync(source, data);
            return OsdTools.Hash(data);
        }
        var sourceHash = await SaveSource();
        async Task<object> FilePin(string name, byte[] bytes)
        {
            string path = Path.Combine(folder, name);
            await File.WriteAllBytesAsync(path, bytes);
            return new { path, sha256 = OsdTools.Hash(bytes) };
        }
        var interpreter = await FilePin("Cell.snci", [1, 2, 3]);
        var post = await FilePin("Cell.sppx", [4, 5, 6]);
        var catalogData = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "mm.local-plm/1",
            items = new[] { new { id = "checked", reference = "Postprocessors/Cell.sppx", file = post } }
        });
        var catalog = await FilePin("local-plm.json", catalogData);
        var properties = JsonSerializer.SerializeToElement(new object[]
        {
            new { path = "SNCIFile", value = new { editor = "InterpreterFileDialog", reference = "Cell.snci", file = interpreter } },
            new { path = "SPPPLMObject", value = new { editor = "PPPLMSelector", id = "checked", catalog } },
            new { path = "ControlData.LocalCS.RobotBaseAxisID", value = new { editor = "RobotBaseAxisSelector", axis = "Rail" } },
            new { path = "ControlData.DefaultFlips.Flip5x", value = new { editor = "TFlipsPresenter", enabled = true } }
        });
        using var inspection = JsonDocument.Parse(await OsdTools.InspectMachinePropertyEditors(source, sourceHash));
        Assert.Equal("Rail", inspection.RootElement.GetProperty("wcsAxes").EnumerateArray().Single().GetString());
        using var saved = JsonDocument.Parse(await OsdTools.ApplyMachinePropertyEditors(source, sourceHash, properties));
        var output = XDocument.Load(saved.RootElement.GetProperty("draft").GetProperty("path").GetString()!);
        Assert.Equal("Cell.snci", Literal(output, "SNCIFile"));
        Assert.Equal(@"Postprocessors\Cell.sppx", Literal(output, "SPPFile"));
        Assert.Equal("Rail", Literal(output, "RobotBaseAxisID"));
        Assert.Equal("True", Literal(output, "Flip5x"));
        Assert.Empty(output.Descendants("SPPPLMObject"));

        machine.Descendants("DefaultFlips").Single().SetAttributeValue("ReadOnly", "True");
        string lockedHash = await SaveSource();
        var locked = await Assert.ThrowsAsync<McpException>(() => OsdTools.ApplyMachinePropertyEditors(source, lockedHash, properties));
        Assert.Contains("READ_ONLY", locked.Message);
        var stale = await Assert.ThrowsAsync<McpException>(() => OsdTools.ApplyMachinePropertyEditors(source, sourceHash, properties));
        Assert.Contains("DIGEST_MISMATCH", stale.Message);
    }

    private static string? Literal(XDocument doc, string key) =>
        (string?)doc.Descendants(key).Single().Attribute("DefaultValue");

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
