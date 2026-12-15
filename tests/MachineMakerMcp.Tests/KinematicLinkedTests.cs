using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicLinkedTests
{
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
