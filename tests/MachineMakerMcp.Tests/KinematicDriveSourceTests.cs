using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicDriveSourceTests
{
    [Fact]
    public async Task ReopensACompoundMotionAfterMovingXmlAndModelsAndRejectsAnUnrelatedProjection()
    {
        var folder = Directory.CreateTempSubdirectory("drive-sample-");
        try
        {
            var mesh = new KinematicSolidMesh();
            mesh.Box([0,0,0],[20,10,5]);
            byte[] osd = mesh.Encode([0.3,0.5,0.9],default);
            string imagePath = Path.Combine(folder.FullName,"original.osd");
            File.WriteAllBytes(imagePath,osd);
            var input = JsonNode.Parse("""
                {"name":"Compound motion","nodes":[
                  {"id":"Base","kind":"base"},
                  {"id":"Tilt","kind":"rotary","direction":[1,0,0],"address":"B","parent":"Base","min":-60,"max":60,"home":20},
                  {"id":"Spin","kind":"rotary","direction":[0,0,1],"address":"C","parent":"Tilt","min":-90,"max":90},
                  {"id":"Rack","kind":"linear","direction":[0,1,0],"address":"U","parent":"Tilt","min":-8,"max":8},
                  {"id":"Cam","kind":"linear","direction":[1,0,0],"parent":"Rack","min":-6,"max":6,
                    "drive":{"source":"Spin","law":{"type":"expression","expression":"3*sin(pi*x/180)"}}}
                ]}
                """)!;
            input["nodes"]![1]!["image"] = new JsonObject
            {
                ["path"] = imagePath, ["sha256"] = OsdTools.Hash(osd), ["frame"] = "machineHome"
            };
            var drives = JsonSerializer.Deserialize<JsonElement>("""
                [{"target":"Rack","terms":[{"inputs":{"Tilt":1,"Spin":-1},"law":{"type":"sine","amplitude":5}}]}]
                """);
            var draft = JsonNode.Parse(await OsdTools.CreateKinematicDraft(input.Deserialize<JsonElement>(),
                true, editorReady:true, coupledDrives: drives))!;
            Assert.True((bool)draft["driveSourceEmbedded"]!);
            var destination = folder.CreateSubdirectory("moved");
            string xml = Path.Combine(destination.FullName,"Copy.xml");
            File.Copy((string)draft["path"]!,xml);
            var assets = destination.CreateSubdirectory("Images");
            foreach (string file in Directory.EnumerateFiles(Path.Combine((string)draft["folder"]!, "Images")))
                File.Copy(file, Path.Combine(assets.FullName, Path.GetFileName(file)));
            File.Delete(imagePath);
            var document = XDocument.Load(xml);
            var comment = document.Nodes().OfType<XComment>().Single();
            var data = Encoding.UTF8.GetString(Convert.FromBase64String(comment.Value.Split(' ')[1]));
            Assert.DoesNotContain("original.osd",data);
            Assert.DoesNotContain("\"path\"",data);
            var opened = JsonNode.Parse(await OsdTools.RestoreKinematicDrives(xml, (string)draft["sourceSha256"]!))!;
            var args = opened["draftArguments"]!;
            Assert.True(JsonNode.DeepEquals(input["nodes"]![4]!["drive"],args["definition"]!["nodes"]![4]!["drive"]));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(drives.GetRawText()),args["coupledDrives"]));
            Assert.Equal(osd, File.ReadAllBytes((string)args["definition"]!["nodes"]![1]!["image"]!["path"]!));
            Assert.True((bool)args["generateCh"]!);
            Assert.True((bool)args["editorReady"]!);
            var recipe = JsonNode.Parse(data)!;
            recipe["coupledDrives"]![0]!["terms"]![0]!["law"]!["amplitude"] = 4;
            comment.Value = comment.Value.Split(' ')[0] + " " + Convert.ToBase64String(Encoding.UTF8.GetBytes(recipe.ToJsonString()));
            document.Root!.Elements("SCType").Single(e => (string?)e.Attribute("ID") == SchemeDigest.Id).Remove();
            var bad = SchemeDigest.SerializeNew(document);
            File.WriteAllBytes(xml,bad);
            var ex = await Assert.ThrowsAsync<McpException>(() => OsdTools.RestoreKinematicDrives(xml,OsdTools.Hash(bad)));
            Assert.Contains("SOURCE_PROJECTION",ex.Message);
        }
        finally { folder.Delete(true); }
    }
}
