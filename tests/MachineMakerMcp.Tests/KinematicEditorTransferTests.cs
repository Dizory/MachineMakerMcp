using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicEditorTransferTests
{
    [Fact]
    public async Task TransfersOneLimitAndKeepsOriginalSubmachinesAndPose()
    {
        var definition = JsonSerializer.Deserialize<JsonElement>("""
            {"name":"Editor Transfer","group":"MillTurn","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Tilt","kind":"rotary","parent":"Base","direction":[0,1,0],"address":"B2","min":-90,"max":90},
              {"id":"Cut","kind":"tool","parent":"Tilt","number":1},
              {"id":"Part","kind":"workpiece","parent":"Base","number":1}],
             "submachines":[{"id":"OriginalSetup","toolNode":"Cut","workpieceNode":"Part","channel":2}]}
            """);
        var first = Parse(await OsdTools.CreateKinematicDraft(definition, editorReady: true));
        string originalPath = first.GetProperty("path").GetString()!;
        string originalSha = first.GetProperty("sourceSha256").GetString()!;
        using var temp = new TemporaryFolder();
        string copy = Path.Combine(temp.Path, "Edited.xml");
        string Edit(Action<XElement>? extra = null)
        {
            var doc = XDocument.Load(originalPath);
            doc.Root!.Elements("SCType").Single(e => (string?)e.Attribute("ID") == SchemeDigest.Id).Remove();
            var machine = doc.Root.Elements("SCType").Single();
            machine.Element("Group")!.SetAttributeValue("DefaultValue", "Milling");
            machine.Element("SubMachinesList")!.Remove();
            var axis = machine.Element("MachineStateParameters")!.Elements().Single();
            axis.Element("Max")!.SetAttributeValue("DefaultValue", "78");
            axis.Element("DesignTimeValue")!.SetAttributeValue("DefaultValue", "25");
            axis.Element("InitialValue")!.Remove();
            extra?.Invoke(machine);
            byte[] data = SchemeDigest.SerializeNew(doc);
            File.WriteAllBytes(copy, data);
            return OsdTools.Hash(data);
        }

        string editedSha = Edit();
        var result = Parse(await OsdTools.TransferEditorAxisEdits(originalPath, originalSha, copy, editedSha, ["B2"]));
        Assert.Equal("ready", result.GetProperty("status").GetString());
        var codes = result.GetProperty("diagnostics").EnumerateArray().Select(e => e.GetProperty("code").GetString()).ToArray();
        Assert.Contains("EDITOR_GROUP_CHANGED", codes);
        Assert.Contains("EDITOR_SUBMACHINES_LOST", codes);
        var axes = result.GetProperty("axes").EnumerateArray();
        Assert.True(axes.MoveNext());
        Assert.Equal(78, axes.Current.GetProperty("max").GetInt32());
        Assert.Equal(2, axes.Current.EnumerateObject().Count());

        var rebuilt = Parse(await OsdTools.CreateKinematicDraft(result.GetProperty("draftArguments").GetProperty("definition"), editorReady: true));
        var schema = XDocument.Load(rebuilt.GetProperty("path").GetString()!);
        var machine = schema.Root!.Elements("SCType").Single(e => e.Element("Schema") != null);
        Assert.Equal("LatheMilling", (string?)machine.Element("Group")!.Attribute("DefaultValue"));
        Assert.Equal("2", (string?)machine.Element("SubMachinesList")!.Elements().Single().Element("Channel")!.Attribute("DefaultValue"));
        var rebuiltAxis = machine.Element("MachineStateParameters")!.Elements().Single();
        Assert.Equal("78", (string?)rebuiltAxis.Element("Max")!.Attribute("DefaultValue"));
        Assert.Equal("0", (string?)rebuiltAxis.Element("DesignTimeValue")!.Attribute("DefaultValue"));

        string foreign = Edit(e => e.Element("GUID")!.SetAttributeValue("DefaultValue", Guid.NewGuid()));
        var identity = await Assert.ThrowsAsync<McpException>(() =>
            OsdTools.TransferEditorAxisEdits(originalPath, originalSha, copy, foreign, ["B2"]));
        Assert.Contains("IDENTITY: GUID", identity.Message);

        string ambiguous = Edit(e =>
        {
            var state = e.Element("MachineStateParameters")!;
            var duplicate = new XElement(state.Elements().Single());
            duplicate.SetAttributeValue("ID", "Other");
            state.Add(duplicate);
        });
        var conflict = await Assert.ThrowsAsync<McpException>(() =>
            OsdTools.TransferEditorAxisEdits(originalPath, originalSha, copy, ambiguous, ["B2"]));
        Assert.Contains("AXIS: B2", conflict.Message);
    }

    [Fact]
    public void AcceptsSpecializedLinearClassButRefusesReversedMotion()
    {
        var definition = JsonSerializer.Deserialize<JsonElement>(OsdTools.GenerateSplitSwissLayout()).GetProperty("definition");
        var first = KinematicXml.Build(KinematicTree.Parse(definition), definition, "MM_Test", Guid.NewGuid());
        var edited = new XDocument(first);
        XElement Find(string key) => edited.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == key);
        var node = Find("AxisX1");
        var parameter = Find("AxisX1Pos");
        node.SetAttributeValue("Type", "TToolAxisX");
        node.Element("AxisType")!.Remove();
        node.Element("Direction")!.Remove();
        parameter.SetAttributeValue("Type", "TAxisXPosition");
        parameter.Element("Group")!.Remove();
        parameter.Element("Max")!.SetAttributeValue("DefaultValue", "85");
        var transfer = OsdTools.BuildEditorAxisTransfer(first, edited, ["X1"]);
        Assert.Equal(85d, Assert.Single(transfer.Axes)["max"]);
        node.Element("Scale")!.SetAttributeValue("DefaultValue", "-1");
        Assert.Contains("AXIS_IDENTITY", Assert.Throws<McpException>(() =>
            OsdTools.BuildEditorAxisTransfer(first, edited, ["X1"])).Message);
    }

    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private sealed class TemporaryFolder : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("mm-editor-transfer-").FullName;

        public void Dispose()
        {
            File.Delete(System.IO.Path.Combine(Path, "Edited.xml"));
            Directory.Delete(Path);
        }
    }
}
