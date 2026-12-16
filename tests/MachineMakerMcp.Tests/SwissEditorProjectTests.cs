using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissEditorProjectTests
{
    [Fact]
    public async Task MapsTwoNativeBEditsBackToTheProtectedSwissMachine()
    {
        static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
        var settings = Json("""
            {"direct":{"sockets":[{"id":"Front","number":11}]},"reverse":{"sockets":[{"id":"Back","number":21}]}}
            """);
        var definition = Json(OsdTools.GenerateSplitSwissLayout(settings)).GetProperty("definition");
        var project = Json(await OsdTools.CreateSwissEditorProject(definition, 40, 250, 12));
        string path = project.GetProperty("projectPath").GetString()!;
        string sha = project.GetProperty("projectSha256").GetString()!;
        var pages = project.GetProperty("pages").EnumerateArray().ToArray();
        Assert.Equal(2, pages.Length);
        string? merged = null;
        try
        {
            object Edit(int index, int limit, int travel)
            {
                string file = pages[index].GetProperty("path").GetString()!;
                var xml = XDocument.Load(file);
                xml.Root!.Elements("SCType").Single(e => (string?)e.Attribute("ID") == SchemeDigest.Id).Remove();
                var machine = xml.Root.Elements("SCType").Single();
                Assert.Equal("SwissLathe2ChannelTemplate", (string?)machine.Attribute("Type"));
                machine.Element("Schema")!.Elements("SCType").Single(e => (string?)e.Attribute("ID") == "MechanismGuid")
                    .SetAttributeValue("DefaultValue", Guid.NewGuid());
                var state = machine.Element("MachineStateParameters")!;
                state.Element("AxisBPos")!.Element("Address")?.Remove();
                state.Element("AxisBPos")!.Element("Max")!.SetAttributeValue("DefaultValue", $"{limit},0");
                state.Element("AxisZ1Pos")!.Element("Max")!.SetAttributeValue("DefaultValue", travel);
                var bytes = SchemeDigest.SerializeNew(xml);
                File.WriteAllBytes(file, bytes);
                return new { path = file, sha256 = OsdTools.Hash(bytes) };
            }
            var first = Edit(0, 81, 234);
            var conflict = Edit(1, 73, 235);
            var failure = await Assert.ThrowsAsync<McpException>(() =>
                OsdTools.MergeSwissEditorProject(path, sha, JsonSerializer.SerializeToElement(new[] { first, conflict })));
            Assert.Contains("CONFLICT", failure.Message);
            var second = Edit(1, 73, 234);
            var output = Json(await OsdTools.MergeSwissEditorProject(path, sha,
                JsonSerializer.SerializeToElement(new[] { second, first })));
            var draft = output.GetProperty("draft");
            merged = draft.GetProperty("folder").GetString();
            Assert.Equal(2, draft.GetProperty("submachines").GetInt32());
            Assert.True(output.GetProperty("submachinesPreserved").GetBoolean());
            var final = XDocument.Load(draft.GetProperty("path").GetString()!);
            int Limit(string axis) => (int)final.Descendants("MachineStateParameters").Single().Elements()
                .Single(item => (string?)item.Element("Address")?.Attribute("DefaultValue") == axis)
                .Element("Max")!.Attribute("DefaultValue")!;
            Assert.Equal(81, Limit("B1"));
            Assert.Equal(73, Limit("B2"));
            Assert.Equal(234, Limit("Z1"));
            var master = project.GetProperty("master");
            Assert.Equal(master.GetProperty("sourceSha256").GetString(),
                OsdTools.Hash(File.ReadAllBytes(master.GetProperty("path").GetString()!)));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
            if (merged != null) Directory.Delete(merged, true);
        }
    }
}
