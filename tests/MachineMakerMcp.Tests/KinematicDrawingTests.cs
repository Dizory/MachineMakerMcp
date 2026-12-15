using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicDrawingTests
{
    [Fact]
    public async Task DrawingReferencesFollowTheCopyAndRenamedNode()
    {
        var input = JsonSerializer.SerializeToElement(new
        {
            name = "Body", nodes = new object[] { new { id = "Base", kind = "base" },
                new { id = "Arm", parent = "Base", kind = "fixed" } },
            drawingDimensions = new[] { new { view = "Front", orientation = "Vertical", offset = 12.5,
                first = new[] { 0, 0, 0 }, second = new { node = "Arm", local = new[] { 0, 0, 5 }, world = new[] { 0, 0, 5 } },
                lineColor = "#33AABB", textSize = 3.5 } }
        });
        var draft = JsonNode.Parse(await OsdTools.CreateKinematicDraft(input))!;
        var inspection = JsonNode.Parse(await OsdTools.InspectKinematicTemplate((string)draft["path"]!))!;
        var copy = JsonSerializer.SerializeToElement(new { name = "Copy", template = inspection["template"],
            images = new {}, edits = new[] { new { op = "caption", id = "Arm", value = "Slide" } } });
        var second = JsonNode.Parse(await OsdTools.CreateKinematicDraft(copy))!;
        string path = (string)second["path"]!;
        var dim = JsonNode.Parse(await OsdTools.InspectKinematicTemplate(path))!["drawingDimensions"]![0]!;
        Assert.Equal("Slide", (string?)dim["second"]!["nodeName"]);
        Assert.Equal("#33AABB", (string?)dim["lineColor"]);
        Assert.Equal("Vertical", (string?)dim["orientation"]);
        Assert.Equal(5d, (double)dim["second"]!["local"]![2]!);
        var guid = Guid.Parse((string)XDocument.Load(path).Descendants("GUID").Single().Attribute("DefaultValue")!);
        Assert.Equal(guid, Guid.Parse((string)dim["second"]!["mechanismGuid"]!));
        Assert.NotEqual((string?)inspection["drawingDimensions"]![0]!["second"]!["mechanismGuid"],
            (string?)dim["second"]!["mechanismGuid"]);
    }
}
