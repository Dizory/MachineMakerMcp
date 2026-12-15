using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicSubmachinesTests
{
    [Fact]
    public void WritesSubmachinesFromExplicitPairsInInputOrder()
    {
        using var definition = JsonDocument.Parse("""
            {"submachines":[
              {"id":"Main","caption":"Front & main","toolNode":"ToolGroup","workpieceNode":"Part",
               "channel":0,"xAxis":"AxisX","toolAxis":"ToolGroup","originG54BaseNode":"Base"},
              {"id":"Rear","type":"SubMachine","toolNode":"ToolGroup","workpieceNode":"CounterPart","channel":1,"zAxis":"AxisZ"},
              {"id":"Transfer","toolNode":"AxisZ","workpieceNode":"Part","channel":1}
            ]}
            """);
        var machine = new XElement("SCType", new XAttribute("Type", "AbstractMachine"));

        KinematicSubmachines.Append(machine, Tree(), definition.RootElement);

        var entries = machine.Element("SubMachinesList")!.Elements().ToArray();
        Assert.Equal(new[] { "Main", "Rear", "Transfer" }, entries.Select(entry => (string?)entry.Attribute("ID")));
        Assert.All(entries, entry =>
        {
            Assert.Equal("SCType", entry.Name.LocalName);
            Assert.Equal("SubMachine", (string?)entry.Attribute("Type"));
            Assert.Null(entry.Element("UAxisID"));
        });
        Assert.Equal("Front & main", (string?)entries[0].Attribute("Caption"));
        Assert.Equal("ToolGroup", Value(entries[0], "ToolNode"));
        Assert.Equal("Part", Value(entries[0], "WrkNode"));
        Assert.Equal("0", Value(entries[0], "Channel"));
        Assert.Equal("AxisX", Value(entries[0], "XAxisID"));
        Assert.Equal("", Value(entries[0], "YAxisID"));
        Assert.Equal("", Value(entries[0], "ZAxisID"));
        Assert.Equal("ToolGroup", Value(entries[0], "ToolAxisID"));
        Assert.Equal("Schema", Value(entries[0], "OriginG54BaseNode"));
        Assert.Equal("CounterPart", Value(entries[1], "WrkNode"));
        Assert.Equal("AxisZ", Value(entries[1], "ZAxisID"));
        Assert.Equal("1", Value(entries[1], "Channel"));
        Assert.Equal("1", Value(entries[2], "Channel"));
    }

    [Fact]
    public void WritesTrevisanSubmachineWithGroupedMovement()
    {
        using var definition = JsonDocument.Parse("""
            {"submachines":[{"id":"Turning","type":"TrevisanSubMachine","toolNode":"ToolGroup",
              "workpieceNode":"Part","channel":0,"uAxis":"AxisU","approach":["XY","U"],"retract":["U","XY"]}]}
            """);
        var machine = new XElement("SCType");

        KinematicSubmachines.Append(machine, Tree(), definition.RootElement);

        var submachine = Assert.Single(machine.Element("SubMachinesList")!.Elements());
        Assert.Equal("TrevisanSubMachine", (string?)submachine.Attribute("Type"));
        Assert.Equal("AxisU", Value(submachine, "UAxisID"));
        Assert.Equal("XY;U", Value(submachine, "ApproachRule"));
        Assert.Equal("U;XY", Value(submachine, "ReturnRule"));
    }

    [Theory]
    [InlineData(""","type":"Other" """, "type", true)]
    [InlineData(""","type":"" """, "type", true)]
    [InlineData(""","uAxis":"AxisU" """, "uAxis", true)]
    [InlineData(""","type":"TrevisanSubMachine" """, "uAxis", true)]
    [InlineData(""","type":"TrevisanSubMachine","uAxis":"ToolGroup" """, "uAxis", true)]
    [InlineData(""","type":"TrevisanSubMachine","uAxis":"Absent" """, "uAxis", true)]
    [InlineData(""","approach":["XY"] """, "approach[0]", false)]
    [InlineData(""","retract":["U","YX"] """, "retract[1]", true)]
    [InlineData(""","approach":["Unknown"] """, "approach[0]", true)]
    public void RejectsInvalidTypesAxesAndRules(string properties, string property, bool includeY)
    {
        using var definition = JsonDocument.Parse($$"""
            {"submachines":[{"id":"Main","toolNode":"ToolGroup","workpieceNode":"Part","channel":0{{properties}} }]}
            """);
        var machine = new XElement("SCType");

        var error = Assert.Throws<McpException>(() => KinematicSubmachines.Append(machine, Tree(includeY), definition.RootElement));

        Assert.Contains($"submachines[0].{property}", error.Message);
        Assert.Null(machine.Element("SubMachinesList"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"submachines\":[]}")]
    public void LeavesSubmachineListAbsentWithoutExplicitPairs(string json)
    {
        using var definition = JsonDocument.Parse(json);
        var machine = new XElement("SCType");

        KinematicSubmachines.Append(machine, Tree(), definition.RootElement);

        Assert.Null(machine.Element("SubMachinesList"));
    }

    [Theory]
    [InlineData("{\"id\":\"Unknown\",\"toolNode\":\"Absent\",\"workpieceNode\":\"Part\",\"channel\":0}", "toolNode")]
    [InlineData("{\"id\":\"WrongAxis\",\"toolNode\":\"ToolGroup\",\"workpieceNode\":\"Part\",\"channel\":0,\"xAxis\":\"ToolGroup\"}", "xAxis")]
    [InlineData("{\"id\":\"WrongChannel\",\"toolNode\":\"ToolGroup\",\"workpieceNode\":\"Part\",\"channel\":-1}", "channel")]
    [InlineData("{\"id\":\"WrongChannelType\",\"toolNode\":\"ToolGroup\",\"workpieceNode\":\"Part\",\"channel\":\"0\"}", "channel")]
    [InlineData("{\"id\":\"InvalidId!\",\"toolNode\":\"ToolGroup\",\"workpieceNode\":\"Part\",\"channel\":0}", "id")]
    [InlineData("{\"id\":\"Main\",\"toolNode\":\"ToolGroup\",\"workpieceNode\":\"Part\",\"channel\":0}", "id")]
    [InlineData("{\"id\":\"Extra\",\"toolNode\":\"ToolGroup\",\"workpieceNode\":\"Part\",\"channel\":0,\"xml\":\"<SCType/>\"}", "xml")]
    public void RejectsAnInvalidEntryWithoutAttachingAPartialList(string badEntry, string property)
    {
        using var definition = JsonDocument.Parse($$"""
            {"submachines":[{"id":"Main","toolNode":"ToolGroup","workpieceNode":"Part","channel":0},{{badEntry}}]}
            """);
        var machine = new XElement("SCType");

        var error = Assert.Throws<McpException>(() => KinematicSubmachines.Append(machine, Tree(), definition.RootElement));

        Assert.Contains($"submachines[1].{property}", error.Message);
        Assert.Null(machine.Element("SubMachinesList"));
    }

    private static string? Value(XElement element, string property) => (string?)element.Element(property)?.Attribute("DefaultValue");

    private static KinematicTree Tree(bool includeY = true) => new("Test machine", "Test",
    [
        Node("Base", null, "base"),
        Node("AxisX", "Base", "linear", address: "X"),
        Node("AxisY", "Base", "linear", address: includeY ? "Y" : "Y1"),
        Node("AxisZ", "Base", "linear", address: "Z"),
        Node("AxisU", "Base", "linear", address: "U"),
        Node("ToolGroup", "AxisX", "fixed"),
        Node("Part", "Base", "workpiece"),
        Node("CounterPart", "AxisZ", "workpiece", 1)
    ]);

    private static KinematicNode Node(string id, string? parent, string kind, int channel = 0, string? address = null) =>
        new(id, parent, kind, [0, 0, 0], [1, 0, 0], address, -100, 100, 0, 0, "CNC", channel, 0, null);
}
