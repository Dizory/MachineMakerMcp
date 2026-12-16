using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class KinematicAutonomousStandardTests
{
    [Theory]
    [InlineData("AbstractMillMachine", "Milling")]
    [InlineData("AbstractWireEDMMachine", "WireEDM")]
    [InlineData("SwissLathe2ChannelTemplate", "Swiss")]
    public void AutonomousMachineDefinitionMaterializesOnNormalTreeRoute(string id, string group)
    {
        using var inspected = JsonDocument.Parse(OsdTools.InspectStandardTemplate("Autonomous/" + id,
            properties: JsonSerializer.SerializeToElement(new { toolFrame = new { machineStateFlags = true } })));
        var result = inspected.RootElement;
        Assert.False(result.GetProperty("requiresInstalledDeclarations").GetBoolean());
        Assert.Equal(64, result.GetProperty("sha256").GetString()!.Length);
        var definition = result.GetProperty("draftArguments").GetProperty("definition");
        Assert.Equal(group, definition.GetProperty("group").GetString());
        var settings = definition.GetProperty("machineSettings").GetProperty("toolFrame");
        Assert.Equal("NormalVector", settings.GetProperty("format").GetString());
        Assert.True(settings.GetProperty("machineStateFlags").GetBoolean());
        var tree = KinematicTree.ForPreview(definition, out var xml);
        Assert.NotEmpty(tree.Nodes);
        Assert.Equal("AbstractMachine", (string?)xml.Root!.Element("SCType")!.Attribute("Type"));
        Assert.Equal("True", (string?)xml.Descendants("SetMachineStateFlags").Single().Attribute("DefaultValue"));
    }

    [Fact]
    public void StockRobotIdentifierSelectsProfileAndLeavesGeometryToCaller()
    {
        using var profile = JsonDocument.Parse(OsdTools.InspectStandardTemplate("Autonomous/AbbRobotTemplate"));
        Assert.True(profile.RootElement.GetProperty("needsMeasuredRobotSetup").GetBoolean());
        Assert.Equal(JsonValueKind.Null, profile.RootElement.GetProperty("definition").ValueKind);
        var setup = JsonSerializer.SerializeToElement(new
        {
            joints = Enumerable.Range(0, 6).Select(i => new
            {
                point = new[] { 10 * i, 0, 0 }, direction = new[] { 0, 0, 1 }, min = -180, max = 180
            }),
            flange = new { point = new[] { 60, 0, 0 } }
        });
        using var laidOut = JsonDocument.Parse(OsdTools.InspectStandardTemplate("Autonomous/AbbRobotTemplate", setup: setup));
        var definition = laidOut.RootElement.GetProperty("draftArguments").GetProperty("definition");
        Assert.Equal("Quaternion", definition.GetProperty("machineSettings").GetProperty("toolFrame").GetProperty("format").GetString());
        Assert.Equal(6, KinematicTree.ForPreview(definition).Nodes.Count(n => n.IsMotion));
    }

    [Fact]
    public void CatalogKeepsStockAndAutonomousSelectorsSeparate()
    {
        using var catalog = JsonDocument.Parse(OsdTools.InspectStandardTemplate());
        var entry = catalog.RootElement.GetProperty("templates").EnumerateArray()
            .Single(e => e.GetProperty("id").GetString() == "AbstractMillMachine");
        Assert.True(entry.GetProperty("requiresInstalledDeclarations").GetBoolean());
        Assert.Equal("Autonomous/AbstractMillMachine", entry.GetProperty("autonomousId").GetString());
    }
}
