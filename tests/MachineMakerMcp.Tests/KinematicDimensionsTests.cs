using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicDimensionsTests
{
    [Theory]
    [InlineData("[MachineDimensions.Offset]", 12.5)]
    [InlineData("-[MachineDimensions.Offset]", -12.5)]
    [InlineData("[MachineDimensions.Offset]+1550", 1562.5)]
    [InlineData("-12.34", -12.34)]
    public void EvaluatesDimensionExpressions(string expression, double expected)
    {
        using var document = JsonDocument.Parse("""{"machineDimensions":{"Offset":12.5}}""");
        var dimensions = KinematicDimensions.Parse(document.RootElement);

        Assert.Equal(expected, KinematicDimensions.Evaluate(expression, dimensions));
    }

    [Theory]
    [InlineData("[MachineDimensions.Offset]*2")]
    [InlineData("-[MachineDimensions.Offset]+1")]
    [InlineData("[MachineDimensions.Offset]+1+1")]
    [InlineData("-12,34")]
    [InlineData("12\n")]
    public void RejectsUnsupportedSyntax(string expression)
    {
        Assert.Throws<McpException>(() => KinematicDimensions.Evaluate(
            expression, new Dictionary<string, double> { ["Offset"] = 12.5 }));
    }

    [Fact]
    public void ReportsUnknownDimensionByName()
    {
        var error = Assert.Throws<McpException>(() => KinematicDimensions.Evaluate(
            "[MachineDimensions.MissingOffset]", new Dictionary<string, double>()));

        Assert.Contains("MissingOffset", error.Message);
    }

    [Theory]
    [InlineData("""{"machineDimensions":null}""")]
    [InlineData("""{"machineDimensions":{"Offset":1,"Offset":2}}""")]
    [InlineData("""{"machineDimensions":{"Offset":1e999}}""")]
    [InlineData("""{"machineDimensions":{"Offset":"12.5"}}""")]
    [InlineData("""{"machineDimensions":{"bad.name":1}}""")]
    [InlineData("""{"machineDimensions":{"Смещение":1}}""")]
    public void RejectsInvalidDefinitions(string json)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Throws<McpException>(() => KinematicDimensions.Parse(document.RootElement));
    }

    [Fact]
    public void WritesOptionalNumericScTypes()
    {
        using var empty = JsonDocument.Parse("{}");
        using var document = JsonDocument.Parse("""{"machineDimensions":{"Offset":12.5}}""");
        var machine = new XElement("Machine");

        KinematicDimensions.Append(machine, KinematicDimensions.Parse(empty.RootElement));
        Assert.Empty(machine.Elements());

        KinematicDimensions.Append(machine, KinematicDimensions.Parse(document.RootElement));
        var dimensions = Assert.Single(machine.Elements("SCType"));
        Assert.Equal("MachineDimensions", (string?)dimensions.Attribute("ID"));
        Assert.Equal("ComplexType", (string?)dimensions.Attribute("Type"));
        var offset = Assert.Single(dimensions.Elements("SCType"));
        Assert.Equal("Offset", (string?)offset.Attribute("ID"));
        Assert.Equal("Double", (string?)offset.Attribute("Type"));
        Assert.Equal("12.5", (string?)offset.Attribute("DefaultValue"));
    }
}
