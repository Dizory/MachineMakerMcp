using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicEquipmentSelectionTests
{
    [Fact]
    public void SwitchesToEmptyBranchWithoutChangingOtherNodes()
    {
        var schema = XElement.Parse("""
            <Schema>
              <SCType ID="Seat" Type="TMachineNode" IsMechanismSelectorConnector="True">
                <SCType ID="Selector" Type="TCaseNode">
                  <ActiveNode DefaultValue="Table"/>
                  <SCType ID="BareSeat" Type="TMachineNode"/>
                  <SCType ID="Table" Type="TMachineEquipmentBaseNode">
                    <SCType ID="Nested" Type="TMachineNode"/>
                  </SCType>
                </SCType>
              </SCType>
              <SCType ID="OtherSelector" Type="TCaseNode">
                <ActiveNode DefaultValue="Other"/>
                <SCType ID="Other" Type="TMachineNode"/>
              </SCType>
            </Schema>
            """);

        JsonElement Select(string id, string activeNode) =>
            JsonSerializer.SerializeToElement(new[] { new { id, activeNode } });
        var expected = new XElement(schema);
        Assert.Throws<McpException>(() => KinematicEquipmentSelections.Apply(schema, Select("Selector", "Nested")));
        Assert.Throws<McpException>(() => KinematicEquipmentSelections.Apply(schema, Select("OtherSelector", "Other")));
        var duplicate = JsonSerializer.SerializeToElement(new[]
        {
            new { id = "Selector", activeNode = "BareSeat" },
            new { id = "selector", activeNode = "Table" }
        });
        Assert.Throws<McpException>(() => KinematicEquipmentSelections.Apply(schema, duplicate));
        Assert.True(XNode.DeepEquals(expected, schema));

        KinematicEquipmentSelections.Apply(schema, Select("Selector", "BareSeat"));

        expected.Descendants("ActiveNode").First().SetAttributeValue("DefaultValue", "BareSeat");
        Assert.True(XNode.DeepEquals(expected, schema));
        var selector = Assert.Single(KinematicEquipmentSelections.Describe(schema));
        Assert.Equal("Selector", selector.Id);
        Assert.Equal("Seat", selector.Connector);
        Assert.Equal("BareSeat", selector.ActiveNode);
        Assert.Equal(new[] { "BareSeat", "Table" }, selector.Branches);
    }
}
