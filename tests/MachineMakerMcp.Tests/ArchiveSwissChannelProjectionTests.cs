using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveSwissChannelProjectionTests
{
    [Fact]
    public async Task ProjectsCommonChannelMembersAndResolvesClonedAxis()
    {
        using var split = JsonDocument.Parse(OsdTools.GenerateSplitSwissLayout());
        var definition = JsonNode.Parse(split.RootElement.GetProperty("definition").GetRawText())!.AsObject();
        var nodes = definition["nodes"]!.AsArray();
        nodes.Add(JsonNode.Parse("""
            {"id":"SlideFollower","parent":"Base","kind":"linear","direction":[1,0,0],
             "min":-100,"max":100,"drive":{"source":"AxisX1","ratio":1}}
            """));
        var setups = definition["submachines"]!.AsArray();
        var first = setups[0]!.AsObject();
        first["xAxis"] = "SlideFollower";
        first["toolAxis"] = "AxisB1";
        first["inverseAutoLcs"] = true;
        setups.Add(JsonNode.Parse("""
            {"id":"Auxiliary","type":"TrevisanSubMachine","channel":2,
             "toolNode":"ReverseHeadTool1","workpieceNode":"SubSpindle",
             "uAxis":"SlideFollower","xAxis":"AxisX1","toolAxis":"AxisB2"}
            """));

        using var created = JsonDocument.Parse(await OsdTools.CreateMmaProject(default,
            JsonSerializer.SerializeToElement(definition), includeScheme: true));
        string path = created.RootElement.GetProperty("path").GetString()!;
        try
        {
            var schemeOnly = created.RootElement.GetProperty("schemeOnly").EnumerateArray()
                .Select(entry => entry.GetString()).ToArray();
            Assert.Contains("submachines[0].type", schemeOnly);
            Assert.Contains("submachines[0].r1Axis", schemeOnly);
            Assert.Contains("submachines[0].r2Axis", schemeOnly);
            Assert.Contains("submachines[0].inverseAutoLcs", schemeOnly);
            Assert.Contains($"submachines[{setups.Count - 1}].uAxis", schemeOnly);
            Assert.DoesNotContain("submachines[0]", schemeOnly);
            var scheme = XElement.Load(created.RootElement.GetProperty("scheme").GetProperty("path").GetString()!);
            Assert.Contains(scheme.Descendants("SCType"), node => (string?)node.Attribute("Type") == "SubMachine5x");
            Assert.Contains(scheme.Descendants("SCType"), node => (string?)node.Attribute("Type") == "TrevisanSubMachine");

            using var inspected = JsonDocument.Parse(await OsdTools.InspectMmaProject(path, default));
            var rows = inspected.RootElement.GetProperty("project").GetProperty("channelData")
                .GetProperty("submachines").EnumerateArray().ToArray();
            Assert.Equal(setups.Count, rows.Length);
            Assert.All(rows, row => Assert.Equal("SubMachine", row.GetProperty("type").GetString()));
            Assert.Equal(1, rows[0].GetProperty("channel").GetInt32());
            Assert.Equal(2, rows[^1].GetProperty("channel").GetInt32());
            AssertLink(rows[0], "XAxisID", "SlideFollower");
            AssertLink(rows[0], "ToolAxisID", "AxisB1");
            AssertLink(rows[0], "ToolNode", "DirectHeadTool1");
            AssertLink(rows[0], "WrkNode", "MainSpindle");
            AssertLink(rows[^1], "ToolAxisID", "AxisB2");
            Assert.False(rows[^1].GetProperty("links").TryGetProperty("UAxisID", out _));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }

        static void AssertLink(JsonElement row, string key, string name)
        {
            var link = row.GetProperty("links").GetProperty(key);
            Assert.Equal("resolved", link.GetProperty("status").GetString());
            Assert.Equal(name, link.GetProperty("name").GetString());
        }
    }
}
