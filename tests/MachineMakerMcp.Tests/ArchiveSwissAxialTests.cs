using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveSwissAxialTests
{
    [Theory]
    [InlineData("main", "BTools1BlockNode", "BTools2BlockNode", -4, -2, -6, "1")]
    [InlineData("sub", "BTools2BlockNode", "BTools1BlockNode", -2, -4, 6, "2")]
    public async Task WritesOneAxialSetInTheSelectedNativeBlock(string side, string active, string inactive,
        double x, double y, double z, string channel)
    {
        using var input = JsonDocument.Parse("""
            {"name":"Synthetic Swiss axial set","swiss":{
              "layout":"A","axialSide":"SIDE","maxD":30,"maxZ":100,"thickness":16,"bCenter":[1,2,3],
              "axes":{"X1":{"min":-10,"max":10},"Y1":{"min":-10,"max":10},
                      "X2":{"min":-10,"max":10},"Z1":{"min":-10,"max":10},"C1":{"min":-180,"max":180},
                      "Z2":{"min":0,"max":100},"C2":{"min":-180,"max":180},"B":{"min":0,"max":90}},
              "tools":[{"group":"AxialTools","slot":3,"number":33,"origin":[2,4,6]}]},
             "toolChange":{"positions":{"X1":0,"Y1":0}}}
            """.Replace("SIDE", side, StringComparison.Ordinal));
        var definition = input.RootElement;
        if (side == "sub")
        {
            var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.CreateKinematicDraft(definition));
            Assert.Contains("axialSide", error.Message);
        }
        using var output = JsonDocument.Parse(await OsdTools.CreateMmmMechanism(definition, default));
        string path = output.RootElement.GetProperty("path").GetString()!;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            using var stream = zip.GetEntry("mechanismDescription_v2.xml")!.Open();
            var root = XElement.Load(stream);
            XNamespace reference = "http://schemas.microsoft.com/2003/10/Serialization/";
            var ids = root.DescendantsAndSelf().Where(e => e.Attribute(reference + "Id") != null)
                .ToDictionary(e => (string)e.Attribute(reference + "Id")!);
            XElement Child(XElement element, string name) => element.Elements().Single(e => e.Name.LocalName == name);
            XElement Resolve(XElement element) => element.Attribute(reference + "Ref") is { } id ? ids[id.Value] : element;
            var slot = Assert.Single(root.Descendants(), e => e.Name.LocalName == "Name" &&
                e.Value == "AxialToolsTool3").Parent!;
            var incoming = Resolve(Child(slot, "ConnectionPlaces").Elements().First());
            var joint = Resolve(Child(incoming, "Connection"));
            var mount = Resolve(Child(joint, "Parent"));
            Assert.Same(Resolve(Child(root, active)), Resolve(Child(mount, "Owner")));
            Assert.True((bool)Child(Resolve(Child(root, active)), "Enabled"));
            Assert.False((bool)Child(Resolve(Child(root, inactive)), "Enabled"));
            Assert.Equal(channel, Child(slot, "Channel").Value);
            Assert.Equal(33, (int)Child(slot, "N"));
            Assert.Equal(16, (double)Child(root, "AxialToolsThickness"));
            var position = Child(Resolve(Child(slot, "Location")), "Position");
            Assert.Equal(x, (double)Child(position, "x"));
            Assert.Equal(y, (double)Child(position, "y"));
            Assert.Equal(z, (double)Child(position, "z"));
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }
}
