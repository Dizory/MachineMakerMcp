using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicTreeTests
{
    [Fact]
    public void OrdersParentsAndPreservesLocalCoordinates()
    {
        using var json = JsonDocument.Parse("""
            {
              "name": "Test machine",
              "nodes": [
                {"id":"Holder","kind":"tool","parent":"Slide","number":2},
                {"id":"Slide","kind":"linear","parent":"Base","origin":[10,20,30],
                 "direction":[3e200,4e200,0],"address":"X1","min":-5,"max":10,"home":5},
                {"id":"Base","kind":"base"}
              ]
            }
            """);

        var tree = KinematicTree.Parse(json.RootElement);

        Assert.Equal("Milling", tree.Group);
        Assert.Equal(new[] { "Base", "Slide", "Holder" }, tree.Nodes.Select(node => node.Id));
        var slide = tree.Nodes[1];
        Assert.Equal(new[] { 10d, 20d, 30d }, slide.Origin);
        Assert.Equal(0.6, slide.Direction[0], 12);
        Assert.Equal(0.8, slide.Direction[1], 12);
        Assert.Equal(5d, slide.Home);
        Assert.Equal(0d, slide.Design);
        Assert.Equal("CNC", slide.Control);
        Assert.Equal(1, slide.Channel);
        Assert.Equal(2, tree.Nodes[2].Number);
    }

    [Theory]
    [InlineData("""{"id":"Base","kind":"base"},{"id":"Link","kind":"fixed","parent":"Link"}""", "cycle")]
    [InlineData("""{"id":"Base","kind":"base"},{"id":"Link","kind":"fixed","parent":"Other"}""", "unknown parent")]
    [InlineData("""{"id":"Base","kind":"base"},{"id":"Schema","kind":"fixed","parent":"Base"}""", "reserved")]
    [InlineData("""{"id":"Base","kind":"base"},{"id":"COM1","kind":"fixed","parent":"Base"}""", "reserved")]
    [InlineData("""{"id":"Base","kind":"base","parent":null,"kind":"base"}""", "duplicate field")]
    [InlineData("""{"id":"Base","kind":"base"},{"id":"Y","kind":"rotary","parent":"Base","address":"B","direction":[0,0,0],"min":-1,"max":1}""", "direction must not be zero")]
    [InlineData("""{"id":"Base","kind":"base"},{"id":"Y","kind":"linear","parent":"Base","address":"Y","direction":[0,1,0],"min":1,"max":2}""", "outside [min, max]")]
    public void RejectsInvalidTrees(string nodes, string error)
    {
        using var json = JsonDocument.Parse("{\"name\":\"Test\",\"nodes\":[" + nodes + "]}");

        var exception = Assert.Throws<McpException>(() => KinematicTree.Parse(json.RootElement));

        Assert.Contains(error, exception.Message);
    }
}
