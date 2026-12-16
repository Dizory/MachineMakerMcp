using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class KinematicAutonomousTemplateTests
{
    [Fact]
    public void LatheProfilesCanRemoveOptionalNodesAndKeepTheTurret()
    {
        const string id = "Autonomous/LatheMillingMachine_ZX_Turret_B_Tailstock";
        static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
        var root = Json(OsdTools.InspectStandardTemplate(id));
        var extended = Json(OsdTools.InspectStandardTemplate(id,
            parentProfile: root.GetProperty("templateProfile"),
            setup: Json("""{"nodes":[{"id":"ExtraBracket","kind":"fixed","parent":"Base"}]}""")));
        var restored = Json(OsdTools.InspectStandardTemplate(id,
            parentProfile: extended.GetProperty("templateProfile"),
            setup: Json("""{"nodes":[{"id":"ExtraBracket","remove":true}]}""")));
        Assert.Equal(root.GetProperty("sha256").GetString(), restored.GetProperty("sha256").GetString());
        Assert.Equal("MillTurn", restored.GetProperty("family").GetString());
    }

    [Fact]
    public void DerivedTemplateCarriesGeometryBindingsAndLocalOverridesWithoutSetup()
    {
        const string id = "Autonomous/AbstractWireEDMMachine";
        using var root = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id));
        using var geometry = JsonDocument.Parse("""
            {
              "machineDimensions":{"GuideHeight":175},
              "nodes":[
                {"id":"UpperGuide","origin":[0,0,"[MachineDimensions.GuideHeight]"]},
                {"id":"AxisU","max":40}
              ]
            }
            """);
        using var parent = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id,
            setup: geometry.RootElement, parentProfile: root.RootElement.GetProperty("templateProfile")));
        using var childEdits = JsonDocument.Parse("""
            {"machineDimensions":{"GuideHeight":210},"nodes":[{"id":"AxisU","min":-35}]}
            """);
        using var child = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id, name: "DerivedWire",
            setup: childEdits.RootElement, parentProfile: parent.RootElement.GetProperty("templateProfile"),
            properties: JsonSerializer.SerializeToElement(new { toolFrame = new { machineStateFlags = true } })));
        using var saved = JsonDocument.Parse(child.RootElement.GetProperty("templateProfile").GetRawText());
        using var reopened = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id, parentProfile: saved.RootElement));

        Assert.Equal(child.RootElement.GetProperty("sha256").GetString(), reopened.RootElement.GetProperty("sha256").GetString());
        var definition = reopened.RootElement.GetProperty("draftArguments").GetProperty("definition");
        var tree = KinematicTree.ForPreview(definition, out var xml);
        Assert.Equal("DerivedWire", tree.Name);
        Assert.Equal(210d, tree.Nodes.Single(node => node.Id == "UpperGuide").Origin[2]);
        Assert.Equal("AxisV", tree.Nodes.Single(node => node.Id == "UpperGuide").Parent);
        var axis = tree.Nodes.Single(node => node.Id == "AxisU");
        Assert.Equal(-35d, axis.Min);
        Assert.Equal(40d, axis.Max);
        Assert.Equal("True", (string?)xml.Descendants("SetMachineStateFlags").Single().Attribute("DefaultValue"));
    }
}
