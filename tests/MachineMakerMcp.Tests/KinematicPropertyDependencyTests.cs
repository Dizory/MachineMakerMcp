using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class KinematicPropertyDependencyTests
{
    private static readonly KinematicStandardProperties.Property[] Catalog =
    [
        new("ControlData.Input", "number", 2.0, null, null, null, false, null),
        new("Count", "integer", 4, null, null, null, false, null),
        new("Result", "number", 2.0, null, null, null, false, null),
        new("Enabled", "boolean", false, null, null, null, false, null),
        new("Unset", "number", null, null, null, null, false, null)
    ];

    [Fact]
    public void ReadsBothPreparedAndOriginalValuesAcrossAChainInReverseOrder()
    {
        var machine = XElement.Parse("""
            <SCType>
              <ControlData><Input DefaultValue="3" /></ControlData>
            </SCType>
            """);

        Apply(machine, """
            [
              {"path":"Result","value":{"formula":"x + [new:Count] + [new:Count]"}},
              {"path":"Count","value":{"formula":"[new:ControlData.Input] + [ControlData.Input]"}},
              {"path":"ControlData.Input","value":7}
            ]
            """);

        Assert.Equal("7", (string?)machine.Element("ControlData")?.Element("Input")?.Attribute("DefaultValue"));
        Assert.Equal("10", (string?)machine.Element("Count")?.Attribute("DefaultValue"));
        var result = Assert.Single(machine.Elements("Result"));
        var literal = Assert.Single(result.Attributes());
        Assert.Equal(XName.Get("DefaultValue"), literal.Name);
        Assert.Equal("22", literal.Value);
        Assert.Empty(result.Nodes());
    }

    [Fact]
    public void RewritesLiteralResultsWhenTheSameRulesAreReappliedAfterAnInputEdit()
    {
        var machine = new XElement("SCType");
        const string rules = """
            [
              {"path":"Result","value":{"formula":"[new:Count] * 2"}},
              {"path":"Count","value":{"formula":"[new:ControlData.Input] + 1"}}
            ]
            """;

        Apply(machine, rules);
        Assert.Equal("6", (string?)machine.Element("Result")?.Attribute("DefaultValue"));

        Apply(machine, """[{"path":"ControlData.Input","value":6}]""");
        Assert.Equal("6", (string?)machine.Element("Result")?.Attribute("DefaultValue"));
        Apply(machine, rules);
        Assert.Equal("7", (string?)machine.Element("Count")?.Attribute("DefaultValue"));
        Assert.Equal("14", (string?)machine.Element("Result")?.Attribute("DefaultValue"));
    }

    [Theory]
    [InlineData("[new:Count] + 1", "[new:Result]", "cyclic updated references")]
    [InlineData("[new:Result]", "[new:ControlData.Input]", "cyclic updated references")]
    [InlineData("[new:Missing]", "[new:ControlData.Input]", "'Missing' has no readable numeric value")]
    [InlineData("[new:controlData.Input]", "[new:ControlData.Input]", "'controlData.Input' has no readable numeric value")]
    [InlineData("[new:Enabled]", "[new:ControlData.Input]", "'Enabled' has no readable numeric value")]
    [InlineData("[new:Unset]", "[new:ControlData.Input]", "'Unset' has no readable numeric value")]
    [InlineData("[new:Count]", "[new:ControlData.Input] / 2", "formula result must be an Int32 integer")]
    public void RejectsCyclesAndInvalidReferencesOrResultsAtomically(string result, string count, string message)
    {
        var machine = XElement.Parse("""<SCType><Result DefaultValue="8" /></SCType>""");
        var before = new XElement(machine);
        var request = JsonSerializer.SerializeToElement(new object[]
        {
            new { path = "ControlData.Input", value = 7 },
            new { path = "Enabled", value = true },
            new { path = "Result", value = new { formula = result } },
            new { path = "Count", value = new { formula = count } }
        });

        var error = Assert.Throws<McpException>(() => KinematicStandardProperties.Apply(machine, request, Catalog));
        Assert.StartsWith("KINEMATIC_STANDARD_PROPERTIES:", error.Message);
        Assert.Contains(message, error.Message);
        Assert.True(XNode.DeepEquals(before, machine));
    }

    private static void Apply(XElement machine, string json)
    {
        using var request = JsonDocument.Parse(json);
        KinematicStandardProperties.Apply(machine, request.RootElement, Catalog);
    }
}
