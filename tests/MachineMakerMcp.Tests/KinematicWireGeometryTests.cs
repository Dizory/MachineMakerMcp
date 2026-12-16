using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public class KinematicWireGeometryTests
{
    [Fact]
    public async Task GeneratesWirePoseAndDraftFromOneOffsetExample()
    {
        using var dimensions = JsonDocument.Parse("""{"lowerZ":10,"workpieceZ":60,"upperZ":110}""");
        using var limits = JsonDocument.Parse("""{"U":{"min":-60,"max":60}}""");
        using var position = JsonDocument.Parse("""{"X":5,"Y":-4,"U":30,"V":20}""");
        using var generated = JsonDocument.Parse(await OsdTools.GenerateWireEdmGeometry(
            "Wire sample", dimensions.RootElement, limits.RootElement, position.RootElement));
        var result = generated.RootElement;
        var wire = result.GetProperty("wire");
        static double[] Point(JsonElement element, string key) =>
            element.GetProperty(key).EnumerateArray().Select(value => value.GetDouble()).ToArray();
        Assert.Equal(new double[] { 0, 0, 10 }, Point(wire, "lowerEndpoint"));
        Assert.Equal(new double[] { 30, 20, 110 }, Point(wire, "upperEndpoint"));
        Assert.Equal(new double[] { 15, 10, 60 }, Point(wire, "intersection"));
        Assert.Equal(new double[] { 10, 14, 0 }, Point(wire, "intersectionInWorkpiece"));
        Assert.Equal(Math.Atan(Math.Sqrt(1300) / 100) * 180 / Math.PI, wire.GetProperty("tiltDegFromPositiveZ").GetDouble(), 10);
        Assert.Equal(Math.Sqrt(11300), wire.GetProperty("lengthMm").GetDouble(), 10);
        Assert.Equal(4, result.GetProperty("models").GetArrayLength());
        var definition = result.GetProperty("draftArguments").GetProperty("definition");
        using var draft = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(definition));
        Assert.Equal("WireEDM", draft.RootElement.GetProperty("group").GetString());
        var xml = XDocument.Load(draft.RootElement.GetProperty("path").GetString()!);
        Assert.Equal(new[] { "X", "Y", "U", "V" }, xml.Descendants("Address")
            .Select(address => (string?)address.Attribute("DefaultValue")));
        Assert.Equal(4, xml.Descendants("ImageFile").Count());
        Assert.Contains(xml.Descendants("Wire"), wireFlag => (string?)wireFlag.Attribute("DefaultValue") == "True");
    }
}
