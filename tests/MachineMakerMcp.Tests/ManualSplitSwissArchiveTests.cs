using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class ManualSplitSwissArchiveTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WritesSingleManualBOnTheReverseHeadAndPreservesBothChannelsInTheScheme(bool mechanism)
    {
        using var settings = JsonDocument.Parse("""
            {"mode":"manual","axes":{"B":{"home":20,"design":35}},
             "direct":{"sockets":[{"id":"DirectTool","number":11,"origin":[0,3,7]}]},
             "reverse":{"sockets":[{"id":"ReverseTool","number":21,"origin":[0,5,11]}]}}
            """);
        using var generated = JsonDocument.Parse(OsdTools.GenerateSplitSwissLayout(settings.RootElement));
        var definition = generated.RootElement.GetProperty("definition");
        using var result = JsonDocument.Parse(mechanism
            ? await OsdTools.CreateMmmMechanism(definition, default, includeScheme: true, splitSwissGraph: true)
            : await OsdTools.CreateMmaProject(default, definition, includeScheme: true, splitSwissGraph: true));
        var report = result.RootElement;
        string path = report.GetProperty("path").GetString()!;
        string schemePath = report.GetProperty("scheme").GetProperty("path").GetString()!;
        try
        {
            Assert.Equal(mechanism ? ".mmm" : ".mma", Path.GetExtension(path));
            Assert.Equal(JsonValueKind.Null, report.GetProperty("swissLimits").ValueKind);
            var split = Assert.Single(report.GetProperty("splitSwissGraph").EnumerateArray());
            Assert.Equal("B", split.GetProperty("primaryB").GetString());
            Assert.Equal(JsonValueKind.Null, split.GetProperty("auxiliaryAxis").ValueKind);

            using var archive = ZipFile.OpenRead(path);
            using var graphStream = archive.GetEntry("mechanismDescription_v2.xml")!.Open();
            var graph = XElement.Load(graphStream);
            XNamespace serialization = "http://schemas.microsoft.com/2003/10/Serialization/";
            var references = graph.DescendantsAndSelf().Where(e => e.Attribute(serialization + "Id") != null)
                .ToDictionary(e => e.Attribute(serialization + "Id")!.Value);
            XElement Resolve(XElement e) => e.Attribute(serialization + "Ref") is { } id ? references[id.Value] : e;
            XElement Child(XElement p, string key) => Resolve(p.Elements().Single(e => e.Name.LocalName == key));
            XElement OwnerOf(XElement part) => Child(Child(Incoming(part), "Parent"), "Owner");
            XElement Incoming(XElement part) => Child(part, "ConnectionPlaces").Elements().Select(Resolve)
                .Select(p => Child(p, "Connection")).Single(c => Child(Child(c, "Child"), "Owner") == part);
            var owner = mechanism ? graph : Resolve(Child(graph, "Mechanisms").Elements().Single());
            Assert.Equal(8, graph.Descendants().Count(e => e.Name.LocalName == "Address"));
            var tilt = Child(owner, "B");
            var parameter = Child(tilt, "AxisParameters");
            Assert.Equal("B", Child(parameter, "Address").Value);
            Assert.Equal("2", Child(parameter, "Channel").Value);
            Assert.Equal("Manual", Child(parameter, "Control").Value);
            Assert.Equal("ReverseHead", Child(OwnerOf(tilt), "Name").Value);
            Assert.Equal(0, (double)Child(Incoming(tilt), "Min"));
            Assert.Equal(90, (double)Child(Incoming(tilt), "Max"));
            Assert.Equal(20, (double)Child(Incoming(tilt), "Home"));
            Assert.Equal(35, (double)Child(Incoming(tilt), "DesignTimeValue"));
            Assert.Equal("DirectHead", Child(OwnerOf(Child(owner, "BTools1BlockNode")), "Name").Value);
            Assert.Same(tilt, OwnerOf(Child(owner, "BTools2BlockNode")));
            Assert.False((bool)Child(Child(owner, "Y2"), "Enabled"));

            using var schemeStream = archive.GetEntry("MCP/scheme-0000.xml")!.Open();
            var xml = XDocument.Load(schemeStream);
            Assert.Equal(XDocument.Load(schemePath).ToString(SaveOptions.DisableFormatting), xml.ToString(SaveOptions.DisableFormatting));
            Assert.Equal("AxisBPos", (string?)Assert.Single(xml.Descendants("Address"), element => Field(element) == "B")
                .Parent!.Attribute("ID"));
            Assert.DoesNotContain(xml.Descendants("Address"), element => Field(element) is "Y2" or "B1" or "B2");
            var channels = xml.Descendants("SubMachinesList").Single().Elements("SCType").ToDictionary(e => Field(e.Element("ToolNode"))!);
            Assert.Equal("1", Field(channels["DirectTool"].Element("Channel")));
            Assert.Equal("MainSpindle", Field(channels["DirectTool"].Element("WrkNode")));
            Assert.Equal("2", Field(channels["ReverseTool"].Element("Channel")));
            Assert.Equal("SubSpindle", Field(channels["ReverseTool"].Element("WrkNode")));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
            Directory.Delete(Path.GetDirectoryName(schemePath)!, recursive: true);
        }
    }

    private static string? Field(XElement? element) => (string?)element?.Attribute("DefaultValue");
}
