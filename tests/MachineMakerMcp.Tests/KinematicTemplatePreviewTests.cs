using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicTemplatePreviewTests
{
    [Fact]
    public async Task PinnedXmlAppliesEditsAndEquipmentBeforeComputingThePoseWithoutGeometry()
    {
        var folder = Directory.CreateTempSubdirectory("mm-preview-");
        try
        {
            string path = Path.Combine(folder.FullName, "preview.xml");
            using var source = JsonDocument.Parse("""
                {"name":"Fixture","nodes":[{"id":"Base","kind":"base"},
                  {"id":"Table","kind":"rotary","address":"C","parent":"Base","min":-180,"max":180,"direction":[0,0,1]},
                  {"id":"Slide","kind":"linear","address":"X","parent":"Table","min":-20,"max":20,
                   "direction":[1,0,0],"home":4,"design":1,"scale":-1},
                  {"id":"Port","kind":"fixed","parent":"Slide"},
                  {"id":"Jaw","kind":"fixed","parent":"Port","origin":[2,0,0]}],
                 "equipment":[{"connector":"Port","selector":"Choice","branches":["Jaw"],"emptyNode":"Empty","activeNode":"Empty"}]}
                """);
            var xml = KinematicXml.Build(KinematicTree.Parse(source.RootElement), source.RootElement, "Sample", Guid.NewGuid());
            xml.Descendants("Schema").Single().Add(KinematicSettings.Value("ImageFile", @"Images\missing.osd"));
            xml.Save(path);
            string hash = OsdTools.Hash(File.ReadAllBytes(path));
            var definition = JsonSerializer.SerializeToNode(new
            {
                template = new { path, sha256 = hash },
                edits = new[] { new { op = "frame", id = "Port", origin = new[] { 10,0,0 }, rotation = new[] { 0,0,0 } } },
                equipmentSelections = new[] { new { id = "Choice", activeNode = "Jaw" } }
            })!;
            await SwissNativeServer.Run(async call =>
            {
                var response = await call("preview_kinematic_template", new JsonObject
                {
                    ["definition"] = definition, ["positions"] = new JsonObject { ["C"] = 90 }
                });
                var nodes = response["nodes"]!.AsArray();
                var jaw = nodes.Single(n => (string?)n!["id"] == "Jaw")!;
                Assert.True((bool)jaw["active"]!);
                Assert.False((bool)nodes.Single(n => (string?)n!["id"] == "Empty")!["active"]!);
                Assert.Equal(0, (double)jaw["coordinatesMm"]![0]!, 9);
                Assert.Equal(9, (double)jaw["coordinatesMm"]![1]!, 9);
                Assert.Equal(-3, (double)nodes.Single(n => (string?)n!["id"] == "Slide")!["displacement"]!);
            });
            var input = definition.Deserialize<JsonElement>();
            await Assert.ThrowsAsync<McpException>(() => OsdTools.PreviewKinematicTemplate(input,
                JsonSerializer.SerializeToElement(new { X = 21 })));
            Assert.Equal(hash, OsdTools.Hash(File.ReadAllBytes(path)));
            await File.AppendAllTextAsync(path, " ");
            Assert.Contains("DIGEST_MISMATCH", (await Assert.ThrowsAsync<McpException>(
                () => OsdTools.PreviewKinematicTemplate(input))).Message);
        }
        finally { folder.Delete(true); }
    }
}
