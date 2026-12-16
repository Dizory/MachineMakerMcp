using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class KinematicStandardPropertiesTests
{
    [Fact]
    public void NumericFormulasReadOriginalValuesAndApplyAtomically()
    {
        var resources = XElement.Parse("""
            <SCCollection>
              <SCType ID="StockMachine" Type="ComplexType">
                <SCType ID="Distance" Type="Double" DefaultValue="2" />
                <SCType ID="Count" Type="Integer" DefaultValue="4" />
              </SCType>
            </SCCollection>
            """);
        var catalog = KinematicStandardProperties.Inspect(resources.Elements().Single(), [resources]);
        var machine = XElement.Parse("""<SCType><Distance DefaultValue="3" /></SCType>""");
        using var request = JsonDocument.Parse("""
            [
              {"path":"Distance","value":{"formula":"x * 2 + [Count]"}},
              {"path":"Count","value":{"formula":"[Distance] + 2"}}
            ]
            """);
        KinematicStandardProperties.Apply(machine, request.RootElement, catalog);
        Assert.Equal("10", (string?)machine.Element("Distance")?.Attribute("DefaultValue"));
        Assert.Equal("5", (string?)machine.Element("Count")?.Attribute("DefaultValue"));

        var before = new XElement(machine);
        foreach (string formula in new[] { "x / 0", "x / 3", "[distance]", "unknown(1)" })
        {
            var invalid = JsonSerializer.SerializeToElement(new object[]
            {
                new { path = "Distance", value = 2 },
                new { path = "Count", value = new { formula } }
            });
            var error = Assert.Throws<McpException>(() => KinematicStandardProperties.Apply(machine, invalid, catalog));
            Assert.StartsWith("KINEMATIC_STANDARD_PROPERTIES: properties.Count.value:", error.Message);
            Assert.True(XNode.DeepEquals(before, machine));
        }
    }

    [Fact]
    public void DiscoversLiteralSettingsInInheritedGroups()
    {
        var resources = XElement.Parse("""
            <SCCollection>
              <SCType ID="ModeKind" type="Enumerated" DefaultValue="Basic">
                <SCType ID="Basic" type="None" />
                <SCType ID="Advanced" type="None" />
                <SCType ID="InternalMode" type="None" Visible="False" />
              </SCType>
              <SCType ID="TSettings" type="ComplexType" IsDynamic="True">
                <SCType ID="Distance" type="Double" DefaultValue="0.25" DimensionKind="Linear" />
                <SCType ID="Mode" type="ModeKind" />
                <SCType ID="Count" type="Integer" DefaultValue="4" />
                <SCType ID="Active" type="Boolean" DefaultValue="False" />
                <SCType ID="ComputedFlag" type="Boolean" DefaultValue="True" IsDynamic="True" />
                <SCType ID="Derived" type="Double" DefaultValue="[Distance] + 1" />
                <SCType ID="ComputedInches" type="Double" DefaultValue="0" InchDefaultValue="[Distance]" />
                <SCType ID="ObsoleteSetting" type="Boolean" obsolete="True" />
                <SCType ID="ExternalScript" type="FileName" />
                <SCType ID="Reference" type="ReferenceAlias" />
                <SCType ID="Spoofed" type="String" />
                <SCType ID="InternalGroup" type="ComplexType" readOnly="True">
                  <SCType ID="Option" type="Boolean" />
                </SCType>
                <SCType ID="ChoiceGroup" type="ComplexType" IsStructural="True">
                  <SCType ID="Option" type="Boolean" />
                </SCType>
              </SCType>
              <SCType ID="ReferenceAlias" type="String" />
              <SCType ID="BaseMachine" type="ComplexType" Enabled="False">
                <SCType ID="OutputSettings" type="TSettings" />
                <SCType ID="MachineStateParameters" type="ComplexType">
                  <SCType ID="Maximum" type="Double" DefaultValue="10" />
                </SCType>
              </SCType>
              <SCType ID="StockMachine" type="BaseMachine">
                <OutputSettings>
                  <Distance DefaultValue="1.5" />
                  <Spoofed type="Double" DefaultValue="1" />
                  <InternalGroup ReadOnly="False" />
                </OutputSettings>
              </SCType>
            </SCCollection>
            """);
        var catalog = KinematicStandardProperties.Inspect(resources.Elements().Last(), [resources]);
        Assert.Equal(new[] { "OutputSettings.Active", "OutputSettings.Count", "OutputSettings.Distance", "OutputSettings.Mode" },
            catalog.Select(p => p.Path).Order(StringComparer.Ordinal));
        Assert.Equal(1.5, Assert.IsType<double>(catalog.Single(p => p.Path == "OutputSettings.Distance").DefaultValue));
        var mode = catalog.Single(p => p.Path == "OutputSettings.Mode");
        Assert.Equal("Basic", mode.DefaultValue);
        Assert.Equal(new[] { "Basic", "Advanced" }, mode.AllowedValues);
    }

    [Fact]
    public void InheritedPropertiesResolveTypedDefaultsAndWriteOnlyValidatedOverlays()
    {
        var machines = XElement.Parse("""
            <SCCollection>
              <SCType ID="AbstractMachine" Type="ComplexType">
                <SCType ID="Priority" Type="Integer" DefaultValue="1000" />
                <SCType ID="Schema" Type="TMachineNode" />
                <SCType ID="ControlData" Type="ComplexType">
                  <SCType ID="CirclesDivision" Type="Enumerated" DefaultValue="Whole">
                    <SCType ID="Whole" Type="None" />
                    <SCType ID="Halves" Type="None" />
                    <SCType ID="Quadrants" Type="None" Visible="False" />
                  </SCType>
                </SCType>
              </SCType>
              <SCType ID="AbstractMillMachine" Type="AbstractMachine">
                <Schema>
                  <SCType ID="Head" Type="TAxis">
                    <SCType ID="Slide" Type="TAxis" />
                  </SCType>
                </Schema>
                <ControlData><CirclesDivision DefaultValue="Halves" /></ControlData>
              </SCType>
            </SCCollection>
            """);
        var types = XElement.Parse("""
            <SCCollection>
              <SCType ID="TAxis" Type="TMachineNode">
                <VisualProperties><Transparence DefaultValue="0.75" /></VisualProperties>
              </SCType>
              <SCType ID="TMachineNode" Type="ComplexType">
                <SCType ID="ImageFile" Type="FileName" DefaultValue="Private.osd" />
                <SCType ID="VisualProperties" Type="TVisual" />
              </SCType>
              <SCType ID="TVisual" Type="ComplexType">
                <SCType ID="Metallic" Type="Boolean" DefaultValue="False" />
                <SCType ID="Transparence" Type="Double" DefaultValue="0.5" />
              </SCType>
            </SCCollection>
            """);
        var stock = machines.Elements().Last();
        var properties = KinematicStandardProperties.Inspect(stock, [machines, types]).ToDictionary(p => p.Path);
        const string metal = "Schema.Head.Slide.VisualProperties.Metallic";
        const string transparency = "Schema.Head.Slide.VisualProperties.Transparence";
        const string circles = "ControlData.CirclesDivision";
        Assert.False(Assert.IsType<bool>(properties[metal].DefaultValue));
        Assert.Equal(0.75, Assert.IsType<double>(properties[transparency].DefaultValue));
        Assert.Equal(0.5, Assert.IsType<double>(properties["Schema.VisualProperties.Transparence"].DefaultValue));
        Assert.Equal("Halves", Assert.IsType<string>(properties[circles].DefaultValue));
        Assert.Equal(1000, Assert.IsType<int>(properties["Priority"].DefaultValue));
        Assert.Equal(new[] { "Whole", "Halves" }, properties[circles].AllowedValues);
        Assert.DoesNotContain("Schema.Head.ImageFile", properties.Keys);

        var machine = new XElement("SCType", new XAttribute("Type", "AbstractMillMachine"),
            new XElement("Schema", new XElement("Head", new XElement("ImageFile", new XAttribute("DefaultValue", "")))));
        using var request = JsonDocument.Parse("""
            [
              {"path":"Priority","value":35},
              {"path":"Schema.Head.Slide.VisualProperties.Metallic","value":true},
              {"path":"Schema.Head.Slide.VisualProperties.Transparence","value":0.25},
              {"path":"ControlData.CirclesDivision","value":"Whole"}
            ]
            """);
        KinematicStandardProperties.Apply(machine, request.RootElement, properties.Values);
        Assert.Equal("35", (string?)machine.Element("Priority")!.Attribute("DefaultValue"));
        var head = machine.Element("Schema")!.Element("Head")!;
        var visual = head.Element("Slide")!.Element("VisualProperties")!;
        Assert.Equal("True", (string?)visual.Element("Metallic")!.Attribute("DefaultValue"));
        Assert.Equal("0.25", (string?)visual.Element("Transparence")!.Attribute("DefaultValue"));
        Assert.Equal("Whole", (string?)machine.Element("ControlData")!.Element("CirclesDivision")!.Attribute("DefaultValue"));
        Assert.Equal("AbstractMillMachine", (string?)machine.Attribute("Type"));
        Assert.NotNull(head.Element("ImageFile"));
        Assert.Null(head.Element("VisualProperties"));
        Assert.Empty(machine.Descendants("SCType"));

        var before = new XElement(machine);
        foreach (string invalidRequest in new[]
        {
            """[{"path":"Schema.Head.ImageFile","value":"other.osd"}]""",
            """[{"path":"Schema.Head.Slide.VisualProperties.Metallic","value":"True"}]""",
            """[{"path":"Schema.Head.Slide.VisualProperties.Transparence","value":1.25}]""",
            """[{"path":"Schema.Head.Slide.VisualProperties.Transparence","value":1e999}]""",
            """[{"path":"ControlData.CirclesDivision","value":"Quadrants"}]""",
            """[{"path":"ControlData.CirclesDivision","value":"Whole"},{"path":"ControlData.CirclesDivision","value":"Halves"}]"""
        })
        {
            using var invalid = JsonDocument.Parse(invalidRequest);
            Assert.Throws<McpException>(() => KinematicStandardProperties.Apply(machine, invalid.RootElement, properties.Values));
            Assert.True(XNode.DeepEquals(before, machine));
        }
    }
}
