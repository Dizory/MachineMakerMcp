using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicAutonomousSettingsProfileTests
{
    [Fact]
    public void PortableSettingsProfileCanBeDerivedAndRegenerated()
    {
        const string id = "Autonomous/AbstractMillMachine";
        using var parent = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id,
            properties: JsonSerializer.SerializeToElement(new { toolFrame = new { machineStateFlags = true } })));
        var savedParent = parent.RootElement.GetProperty("settingsProfile");
        using var child = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id, parentProfile: savedParent,
            properties: JsonSerializer.SerializeToElement(new { toolFrame = new { format = "Quaternion" } })));
        var derived = child.RootElement;
        Assert.Equal("NormalVector", derived.GetProperty("inheritedProperties").GetProperty("toolFrame").GetProperty("format").GetString());

        using var portable = JsonDocument.Parse(derived.GetProperty("settingsProfile").GetRawText());
        using var regenerated = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id, parentProfile: portable.RootElement));
        var result = regenerated.RootElement;
        Assert.Equal(derived.GetProperty("sha256").GetString(), result.GetProperty("sha256").GetString());
        var definition = result.GetProperty("draftArguments").GetProperty("definition");
        var settings = definition.GetProperty("machineSettings");
        Assert.Equal("Quaternion", settings.GetProperty("toolFrame").GetProperty("format").GetString());
        Assert.True(settings.GetProperty("localCS").GetProperty("degrees").GetBoolean());
        KinematicTree.ForPreview(definition, out var xml);
        Assert.Equal("True", (string?)xml.Descendants("SetMachineStateFlags").Single().Attribute("DefaultValue"));
        Assert.Throws<McpException>(() => OsdTools.InspectStandardTemplate("Autonomous/AbstractWireEDMMachine",
            parentProfile: portable.RootElement));
    }
}
