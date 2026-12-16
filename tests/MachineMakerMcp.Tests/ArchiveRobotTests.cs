using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveRobotTests
{
    [Theory]
    [InlineData("RRRRRR", "Robot6Axes", null)]
    [InlineData("RRRRRRR", "Cobot7Axes", null)]
    [InlineData("RRPR", "Scara4Axes", "Standard")]
    [InlineData("PRRR", "Scara4Axes", "ColumnType")]
    public async Task SupportedContractKeepsJointIndicesAndCollapsesFixedFrames(string kinds, string type, string? scara)
    {
        var nodes = new List<object>
        {
            new { id = "Base", kind = "base" },
            new { id = "Riser", parent = "Base", kind = "fixed", origin = new[] { 0, 0, 25 } }
        };
        for (int i = 0; i < kinds.Length; i++)
            nodes.Add(new
            {
                id = "Joint" + (i + 1),
                parent = i == 0 ? "Riser" : "Joint" + i,
                kind = kinds[i] == 'R' ? "rotary" : "linear",
                address = "A" + (i + 1),
                min = -180,
                max = 180,
                channel = 1,
                direction = new[] { 0, 0, 1 },
                origin = new[] { 0, 0, 10 }
            });
        nodes.Add(new { id = "Spacer", parent = "Joint" + kinds.Length, kind = "fixed", origin = new[] { 0, 0, 12 } });
        nodes.Add(new { id = "TCP", parent = "Spacer", kind = "tool", number = 1, origin = new[] { 0, 0, 5 } });
        var definition = JsonSerializer.SerializeToElement(new { name = "Synthetic", group = "Robot", nodes });
        var graph = (await ArchiveGraph.Build(definition, generateCh: false, default)).Root;
        XNamespace serialization = "http://schemas.microsoft.com/2003/10/Serialization/";
        XNamespace instance = "http://www.w3.org/2001/XMLSchema-instance";
        Assert.Equal(type, ((string)graph.Attribute(instance + "type")!).Split(':')[^1]);
        var archivedNodes = Child(graph, "Nodes").Elements().Select(Resolve).ToArray();
        Assert.Equal(kinds.Length + 1, archivedNodes.Length);
        Assert.Equal("35", Child(Child(Child(archivedNodes[1], "Location"), "Matrix"), "m23").Value);
        Assert.DoesNotContain(graph.Descendants(), e => e.Name.LocalName == "Name" && e.Value is "Riser" or "Spacer");
        var sockets = Child(archivedNodes[^1], "ConnectionPlaces").Elements().Select(Resolve).ToArray();
        Assert.Equal("Flange", Child(sockets[1], "Caption").Value);
        Assert.Equal("12", Child(Child(Child(sockets[1], "Location"), "Matrix"), "m23").Value);
        Assert.Equal("TCP", Child(sockets[2], "Caption").Value);
        Assert.Equal("17", Child(Child(Child(sockets[2], "Location"), "Matrix"), "m23").Value);
        if (scara != null)
        {
            Assert.Equal(scara, Child(graph, "CurrentKinematicType").Value);
            Assert.Equal("Joint4", Child(Resolve(Child(graph, "Joint4")), "Name").Value);
            Assert.EndsWith(scara == "Standard" ? "LinearConnection" : "RotaryConnection",
                (string)Resolve(Child(graph, "ConnectionA3")).Attribute(instance + "type")!);
        }

        static XElement Child(XElement element, string name) => element.Elements().Single(e => e.Name.LocalName == name);
        XElement Resolve(XElement element) => element.Attribute(serialization + "Ref") is { } reference
            ? graph.DescendantsAndSelf().Single(e => (string?)e.Attribute(serialization + "Id") == reference.Value)
            : element;
    }
}
