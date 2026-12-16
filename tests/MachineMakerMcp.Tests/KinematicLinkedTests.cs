using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicLinkedTests
{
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
