using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicLinkedTests
{
    [SwissNativeFact]
    public Task RadialSlidesRestoreOneAddressAndThreeNativeJoints() => SwissNativeServer.Run(async call =>
    {
        var source = await call("create_kinematic_draft", JsonNode.Parse("""
            {"definition":{"name":"Radial slide","nodes":[
              {"kind":"base","id":"Base"},
              {"kind":"linear","id":"Slide","parent":"Base","direction":[1,0,0],"address":"Q","min":0,"max":25},
              {"kind":"tool","id":"Head","parent":"Base","number":1},
              {"kind":"workpiece","id":"Table","parent":"Base","number":1}
            ]}}
            """)!);
        var template = new { path = (string)source["path"]!, sha256 = (string)source["sourceSha256"]! };
        var definition = new { name = "Radial slides", template, images = new {},
            edits = new[] { new { op = "linkedCopies", id = "Slide", count = 2 } } };
        var draft = await call("create_kinematic_draft", JsonSerializer.SerializeToNode(new { definition, editorReady = true })!);
        Assert.True((bool)draft["machineCoreVerified"]!);
        var doc = XDocument.Load((string)draft["path"]!);
        Assert.Equal("Q", (string?)Assert.Single(doc.Descendants("Address")).Attribute("DefaultValue"));
        Assert.Equal(2, doc.Descendants().Attributes("IsClonedByNode").Count());
        var reopened = new { path = (string)draft["path"]!, sha256 = (string)draft["sourceSha256"]! };
        var preview = await call("preview_kinematic_template", JsonSerializer.SerializeToNode(new
            { definition = new { template = reopened }, positions = new { Q = 12 } })!);
        var slides = preview["nodes"]!.AsArray().Where(n => (string?)n!["address"] == "Q").ToArray();
        Assert.Equal(3, slides.Length);
        for (int i = 0; i < slides.Length; i++)
        {
            var p = slides[i]!["coordinatesMm"]!;
            Assert.Equal(12 * Math.Cos(i * 2 * Math.PI / 3), (double)p[0]!, 7);
            Assert.Equal(12 * Math.Sin(i * 2 * Math.PI / 3), (double)p[1]!, 7);
        }
    });

    [SwissNativeFact]
    public Task OffsetLeafMovesOnlyItsLocalImageBeforeNativeDuplication() => SwissNativeServer.Run(async call =>
    {
        var mesh = new KinematicSolidMesh();
        mesh.Box([0, 0, 0], [4, 5, 6]);
        var model = mesh.Encode([0.3, 0.4, 0.5], default);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".osd");
        await File.WriteAllBytesAsync(path, model);
        var image = new { path, sha256 = OsdTools.Hash(model) };
        var source = await call("create_kinematic_draft", JsonSerializer.SerializeToNode(new
        {
            definition = new { name = "Offset leaf", nodes = new object[]
            {
                new { id = "Base", kind = "base" },
                new { id = "Jaw", parent = "Base", kind = "fixed", origin = new[] { 12, 0, 0 }, image },
                new { id = "Head", parent = "Base", kind = "tool", number = 1 },
                new { id = "Table", parent = "Base", kind = "workpiece", number = 1 }
            } }
        })!);
        var template = new { path = (string)source["path"]!, sha256 = (string)source["sourceSha256"]! };
        var definition = new { name = "Radial set", template, images = new { Jaw = image },
            edits = new[] { new { op = "linkedCopies", id = "Jaw", count = 2, bakeFrame = true } } };
        var draft = await call("create_kinematic_draft", JsonSerializer.SerializeToNode(new { definition, editorReady = true })!);
        Assert.True((bool)draft["machineCoreVerified"]!);
        Assert.Equal(3, draft["bakedImageFrames"]!.AsObject().Count);
        var xml = XDocument.Load((string)draft["path"]!);
        var nodes = xml.Descendants("SCType").Where(n => n.Element("ImageFile") != null).ToArray();
        Assert.Equal(3, nodes.Length);
        Assert.Null(nodes[0].Element("Matrix"));
        for (int i = 0; i < nodes.Length; i++)
        {
            var file = Path.Combine((string)draft["folder"]!, "Images", (string)nodes[i].Attribute("ID")! + ".osd");
            var local = OsdExchange.Read(File.ReadAllBytes(file), default, out _).matrixRowMajor;
            var world = KinematicPoses.Multiply(KinematicClones.Matrix(nodes[i]), local);
            Assert.Equal(12 * Math.Cos(i * 2 * Math.PI / 3), world[3], 7);
            Assert.Equal(12 * Math.Sin(i * 2 * Math.PI / 3), world[7], 7);
        }
        Assert.Equal(model, File.ReadAllBytes(path));
    });

    [Fact]
    public async Task ResizesNativeCopySetInSeparateDraft()
    {
        var definition = JsonSerializer.SerializeToElement(new { name = "Fixture", nodes = new object[]
        {
            new { id = "Base", kind = "base" },
            new { id = "Jaw", parent = "Base", kind = "fixed" }
        } });
        var draft = JsonNode.Parse(await OsdTools.CreateKinematicDraft(definition))!;
        async Task<string> Resize(string source, int count)
        {
            var template = JsonNode.Parse(await OsdTools.InspectKinematicTemplate(source))!["template"];
            var request = JsonSerializer.SerializeToElement(new { name = "Array", template, images = new {},
                edits = new[] { new { op = "linkedCopies", id = "Jaw", count } } });
            return (string)JsonNode.Parse(await OsdTools.CreateKinematicDraft(request))!["path"]!;
        }
        var three = await Resize((string)draft["path"]!, 2);
        var one = await Resize(three, 0);
        Assert.Empty(XDocument.Load(one).Descendants().Attributes("IsClonedByNode"));
        var links = XDocument.Load(three).Descendants().Attributes("IsClonedByNode").ToArray();
        Assert.Equal(2, links.Length);
        Assert.All(links, link => Assert.Equal("Jaw", link.Value));
        Assert.Equal("Jaw_2", (string?)links.Last().Parent!.Attribute("ID"));
    }
}
