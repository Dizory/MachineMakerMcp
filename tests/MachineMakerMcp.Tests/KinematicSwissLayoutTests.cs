using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicSwissLayoutTests
{
    [Theory]
    [InlineData(null, false, false)]
    [InlineData("A", false, false)]
    [InlineData("B", true, false)]
    [InlineData("C", false, true)]
    [InlineData("D", true, true)]
    [InlineData("JSL", true, false)]
    public void SwissLayoutUsesNativeRolesAndAddressBasedCommands(string? layout, bool x2AlongX, bool y2AlongY)
    {
        var input = JsonNode.Parse("""
            {"name":"Synthetic layout","swiss":{
              "maxD":30,"maxZ":100,"thickness":10,"bCenter":[1,2,3],
              "axes":{
                "X1":{"min":10,"max":20,"home":12,"design":1},
                "Y1":{"min":-10,"max":-5,"home":-7,"design":-2},
                "X2":{"min":-10,"max":10},"Y2":{"min":-10,"max":10},
                "Z1":{"min":-10,"max":10},"C1":{"min":-180,"max":180},
                "Z2":{"min":0,"max":100},"C2":{"min":-180,"max":180},
                "B":{"min":0,"max":90}
              },
              "tools":[{"group":"AxialTools","slot":1,"number":1,"origin":[0,0,0]}]
            },"toolChange":{"positions":{"X1":13,"Y1":-7}}}
            """)!;
        if (layout != null) input["swiss"]!["layout"] = layout;
        var definition = JsonSerializer.SerializeToElement(input);
        bool jsl = layout == "JSL";
        var tree = KinematicTree.ForCollision(definition, out var xml, out var normalization, out var approximated);
        Assert.False(approximated);
        Assert.Empty(normalization);

        var machine = xml.Root!.Element("SCType")!;
        var schema = machine.Element("Schema")!;
        var y1 = schema.Element("AxisY1")!;
        var x1 = y1.Element("AxisX1")!;
        Assert.NotNull(x1.Element("AxisB"));
        Assert.Equal(jsl ? "X1" : null, (string?)y1.Attribute("Caption"));
        Assert.Equal(jsl ? "Y1" : null, (string?)x1.Attribute("Caption"));
        CheckDirection(x1, jsl, "Y");
        CheckDirection(y1, jsl, "X");
        CheckDirection(schema.Element("AxisX2")!, x2AlongX, "X");
        CheckDirection(schema.Element("AxisY2")!, y2AlongY, "Y");

        var state = machine.Element("MachineStateParameters")!;
        var xPos = state.Element(jsl ? "AxisY1Pos" : "AxisX1Pos")!;
        var yPos = state.Element(jsl ? "AxisX1Pos" : "AxisY1Pos")!;
        Assert.Equal("X1", Value(xPos.Element("Address")!));
        Assert.Equal("Y1", Value(yPos.Element("Address")!));
        Assert.Equal("10", Value(xPos.Element("Min")!));
        Assert.Equal("-7", Value(yPos.Element("InitialValue")!));
        Assert.Equal("X1(13) Y1(-7)", Value(machine.Element("ToolChangeMachineState")!));

        var commands = JsonSerializer.SerializeToElement(new { X1 = 14, Y1 = -8, X2 = 5, Y2 = 7, Z2 = 4 });
        var poses = KinematicPoses.Solve(tree, commands).ToDictionary(p => p.Node.Id);
        Assert.Equal(jsl ? "X1" : "Y1", poses["AxisY1"].Node.Address);
        Assert.Equal(jsl ? "Y1" : "X1", poses["AxisX1"].Node.Address);
        Assert.Equal(jsl ? new[] { 13d, 0, 0 } : new[] { 0d, -6, 0 }, Position("AxisY1"));
        Assert.Equal(new[] { 14d, -4, 3 }, Position("AxisB"));
        Assert.Equal(x2AlongX ? new[] { 5d, 0, -4 } : new[] { 0d, 5, -4 }, Position("AxisZ2"));
        Assert.Equal(y2AlongY ? new[] { 0d, 7, 0 } : new[] { 7d, 0, 0 }, Position("AxisY2"));

        double[] Position(string node) => [poses[node].World[3], poses[node].World[7], poses[node].World[11]];
    }

    private static void CheckDirection(XElement element, bool overridden, string axis)
    {
        var direction = element.Element("Direction");
        if (!overridden)
        {
            Assert.Null(direction);
            return;
        }
        foreach (string component in new[] { "X", "Y", "Z" })
            Assert.Equal(component == axis ? "1" : "0", Value(direction!.Element(component)!));
    }

    private static string? Value(XElement element) => (string?)element.Attribute("DefaultValue");
}
