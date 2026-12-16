using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicCellXmlTests
{
    [Fact]
    public async Task ReconnectsPortableXmlGraphAndChecksTreeAndGeometry()
    {
        var head = Json(await OsdTools.GenerateMultiHead(
            Json("""{"name":"Head","nodes":[{"id":"Base","kind":"base"}]}"""),
            Json("""
                {"id":"Head","parent":"Base","body":{"size":[8,6,4]},
                 "modules":[{"id":"Cut","sockets":[{"id":"Tip","number":11}]}]}
                """)));
        var headTree = head.GetProperty("definition");
        string headFolder = Path.GetDirectoryName(KinematicTree.Parse(headTree).Nodes.Single(node => node.Image != null).Image!.Path)!;
        string? savedFolder = null;
        string? editedFolder = null;
        try
        {
            var modules = JsonSerializer.SerializeToElement(new object[]
            {
                new { @namespace = "head", definition = headTree, addresses = new { },
                    connectors = head.GetProperty("cellConnectors"), connection = new { host = "rail:First", mount = "Mount" } },
                Json("""
                    {"namespace":"rail","addresses":{"X":"E1","C":"C2"},"definition":{"name":"Rail",
                     "machineDimensions":{"Offset":5},"nodes":[{"id":"Base","kind":"base"},
                      {"id":"Travel","parent":"Base","kind":"linear","address":"X","direction":[1,0,0],"min":-100,"max":100},
                      {"id":"Dock","parent":"Travel","kind":"fixed","origin":[40,0,0]},
                      {"id":"Spin","parent":"Base","kind":"rotary","address":"C","direction":[0,0,1],"min":-180,"max":180}]},
                     "connectors":[{"id":"First","node":"Travel","kind":"head","role":"out"},
                                   {"id":"Second","node":"Dock","kind":"head","role":"out"}]}
                    """),
                Json("""
                    {"namespace":"table","addresses":{},"definition":{"name":"Table","nodes":[
                     {"id":"Base","kind":"base"},{"id":"Part","parent":"Base","kind":"workpiece","number":1}]}}
                    """)
            });
            var links = Json("""
                [{"kind":"workpieceSpindle","workpiece":"table:Part","axis":"rail:Spin"},
                 {"kind":"toolFeed","tool":"head:Tip","axis":"rail:Travel","coordinate":"X"}]
                """);
            var saved = Json(await OsdTools.SaveKinematicCell("Cell", "Milling", modules, links, xmlOnly: true));
            savedFolder = saved.GetProperty("folder").GetString()!;
            Assert.False(File.Exists(Path.Combine(savedFolder, "cell.mm.json")));
            string xml = saved.GetProperty("path").GetString()!;
            string pin = saved.GetProperty("sourceSha256").GetString()!;

            var opened = Json(await OsdTools.OpenKinematicCell(xml, pin,
                reconnect: Json("""[{"namespace":"head","connection":{"host":"rail:Second","mount":"Mount"}}]""")));
            var tree = KinematicTree.ForPreview(opened.GetProperty("draftArguments").GetProperty("definition"));
            Assert.Contains(tree.Nodes, node => node.Id == "head_MountFrame" && node.Parent == "rail_Dock");
            Assert.Equal("rail_Spin", tree.Nodes.Single(node => node.Id == "table_Part").SpindleAxis);
            Assert.Equal("rail_Travel", tree.Nodes.Single(node => node.Id == "head_Tip").FeedAxes["xAxis"]);
            Assert.Equal(5d, tree.Dimensions["rail_Offset"]);

            var save = opened.GetProperty("saveArguments");
            Assert.True(save.GetProperty("xmlOnly").GetBoolean());
            var edited = Json(await OsdTools.SaveKinematicCell("Cell", "Milling",
                save.GetProperty("modules"), save.GetProperty("links"), xmlOnly: true));
            editedFolder = edited.GetProperty("folder").GetString()!;
            string changedXml = edited.GetProperty("path").GetString()!;
            string changedPin = edited.GetProperty("sourceSha256").GetString()!;
            var reopened = Json(await OsdTools.OpenKinematicCell(changedXml, changedPin));
            Assert.True(reopened.GetProperty("savedXmlVerified").GetBoolean());

            string model = Directory.GetFiles(Path.Combine(editedFolder, "Images"), "*.osd").Single();
            File.AppendAllText(model, " ");
            await Assert.ThrowsAsync<McpException>(() => OsdTools.OpenKinematicCell(changedXml, changedPin));

            var doc = XDocument.Load(xml);
            doc.Root!.Elements("SCType").Single(node => (string?)node.Attribute("ID") == SchemeDigest.Id).Remove();
            doc.Descendants("SpindleParamID").Single().SetAttributeValue("DefaultValue", "OtherSpindle");
            byte[] forged = SchemeDigest.SerializeNew(doc);
            File.WriteAllBytes(xml, forged);
            var failure = await Assert.ThrowsAsync<McpException>(() => OsdTools.OpenKinematicCell(xml, OsdTools.Hash(forged)));
            Assert.Equal("KINEMATIC_EDITOR_DATA_LOSS", failure.Message);
        }
        finally
        {
            foreach (string? folder in new[] { headFolder, savedFolder, editedFolder })
                if (folder != null && Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    private static JsonElement Json(string source) => JsonSerializer.Deserialize<JsonElement>(source);
}
