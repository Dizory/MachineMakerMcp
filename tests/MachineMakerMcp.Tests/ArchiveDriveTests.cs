using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveDriveTests
{
    [Fact]
    public async Task RoundTripsNativeAxisCloneWithoutCreatingAnotherCommandAddress()
    {
        var kinematics = JsonNode.Parse("""
            {"name":"Fixture","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Slide","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X",
               "min":-25,"max":30,"home":3,"design":2},
              {"id":"Follower","kind":"linear","parent":"Base","origin":[0,15,0],"direction":[1,0,0],
               "min":-25,"max":30,"drive":{"source":"Slide","ratio":1}}
            ]}
            """)!;
        using var created = JsonDocument.Parse(await OsdTools.CreateMmmMechanism(
            JsonSerializer.SerializeToElement(kinematics), default));
        string path = created.RootElement.GetProperty("path").GetString()!;
        Assert.Equal(1, created.RootElement.GetProperty("axes").GetInt32());
        string hash = created.RootElement.GetProperty("sha256").GetString()!;
        using (var zip = ZipFile.OpenRead(path))
        using (var stream = zip.GetEntry("mechanismDescription_v2.xml")!.Open())
        {
            var root = XElement.Load(stream);
            Assert.Equal(2, root.Elements().Single(e => e.Name.LocalName == "Nodes").Elements().Count());
            var clone = Assert.Single(root.Elements().Single(e => e.Name.LocalName == "m_ClonedNodes").Elements());
            Assert.True(clone.Elements().Single(e => e.Name.LocalName == "Value").HasElements);
            Assert.All(root.Descendants().Where(e => e.Name.LocalName == "Address"), e => Assert.Equal("X", e.Value));
            Assert.All(root.Descendants().Where(e => e.Name.LocalName == "LinkedAxisName"), e => Assert.Empty(e.Value));
        }
        using var opened = JsonDocument.Parse(await OsdTools.ReopenMmmMechanism(path, hash, default));
        var definition = opened.RootElement.GetProperty("draftArguments").GetProperty("definition");
        var follower = definition.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == "Follower");
        Assert.False(follower.TryGetProperty("address", out _));
        Assert.Equal("Slide", follower.GetProperty("drive").GetProperty("source").GetString());
        var poses = KinematicPoses.Solve(KinematicTree.ForPreview(definition),
            JsonSerializer.SerializeToElement(new { X = 12 })).ToDictionary(p => p.Node.Id);
        Assert.Equal(poses["Slide"].World[3], poses["Follower"].World[3]);
        Assert.Equal(15, poses["Follower"].World[7]);

        kinematics["nodes"]![2]!["drive"]!["ratio"] = 0.5;
        var unsupported = await Assert.ThrowsAsync<McpException>(() => OsdTools.CreateMmmMechanism(
            JsonSerializer.SerializeToElement(kinematics), default));
        Assert.Contains("MMM_DRIVE_REQUIRES_SCHEME", unsupported.Message);
    }
}
