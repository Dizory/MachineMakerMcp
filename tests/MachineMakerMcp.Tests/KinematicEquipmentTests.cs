using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicEquipmentTests
{
    [Theory]
    [InlineData("RotaryTable", false)]
    [InlineData("BareSeat", true)]
    public void WritesSelectableEquipmentWithItsAxisAndWorkpiece(string active, bool inactive)
    {
        var definition = Fixture(active);
        var tree = KinematicTree.Parse(definition);
        var doc = KinematicXml.Build(tree, definition, "Mill", Guid.Empty);
        var machine = doc.Root!.Element("SCType")!;
        var connector = Child(machine.Element("Schema")!, "Seat");
        Assert.Equal("TMachineNode", (string?)connector.Attribute("Type"));
        Assert.Equal("True", (string?)connector.Attribute("IsMechanismSelectorConnector"));
        Assert.Equal("12", Value(connector.Element("Matrix")!.Element("SCType")!));
        var selector = Child(connector, "TableSelector");
        Assert.Equal("TCaseNode", (string?)selector.Attribute("Type"));
        Assert.Equal(active, Value(selector.Element("ActiveNode")!));
        Assert.Empty(Child(selector, "BareSeat").Elements());
        var module = Child(selector, "RotaryTable");
        Assert.Equal("TMachineEquipmentBaseNode", (string?)module.Attribute("Type"));
        Assert.Equal("MachineEquipment", Value(Child(module, "MechanismType")));
        var pose = Child(module.Element("Matrix")!, "EquipmentPose");
        Assert.Equal("4", Value(pose.Element("Translation")!.Element("X")!));
        Assert.Equal("20", Value(pose.Element("Rotation")!.Element("R2")!));
        Assert.Equal("EulerXYZ", Value(pose.Element("Rotation")!.Element("Convention")!));
        foreach (var (group, field, key) in new[] {
            ("Translation", "X", "X"), ("Translation", "Y", "Y"), ("Translation", "Z", "Z"),
            ("Rotation", "R1", "Rx"), ("Rotation", "R2", "Ry"), ("Rotation", "R3", "Rz")
        })
            Assert.Equal(Value(pose.Element(group)!.Element(field)!),
                Value(module.Element("TransformData")!.Element(key)!));

        var rotary = Child(module, "Tilt");
        var workpiece = Child(Child(rotary, "PartWorkpieceWrapper"), "Part");
        Assert.Equal("TiltPos", Value(rotary.Element("ParameterName")!));
        Assert.Equal("TiltPos", Value(workpiece.Element("SpindleParamID")!));
        Assert.Equal("A", Value(Child(machine.Element("MachineStateParameters")!, "TiltPos").Element("Address")!));
        Assert.Equal("Part", Value(Child(machine.Element("SubMachinesList")!, "Mounted").Element("WrkNode")!));
        Assert.Equal(inactive, tree.Equipment.IsInactive("Part"));
        Assert.Equal(inactive, tree.Equipment.IsInactive("Tilt"));
        Assert.False(tree.Equipment.IsInactive("Seat"));
        Assert.False(tree.Equipment.IsInactive("Tool"));
    }

    [Fact]
    public void RejectsUnknownActiveBranch()
    {
        var error = Assert.Throws<McpException>(() => KinematicTree.Parse(Fixture("Missing")));
        Assert.Contains("equipment[0].activeNode", error.Message);
    }

    private static JsonElement Fixture(string active) => JsonSerializer.SerializeToElement(new
    {
        name = "Synthetic mill",
        nodes = new object[]
        {
            new { id = "Base", kind = "base" },
            new { id = "Tool", parent = "Base", kind = "tool", number = 1 },
            new { id = "Seat", parent = "Base", kind = "fixed", origin = new[] { 12, 0, 0 } },
            new { id = "RotaryTable", parent = "Seat", kind = "fixed", origin = new[] { 4, -6, 9 },
                rotation = new[] { 10, 20, 30 } },
            new { id = "Tilt", parent = "RotaryTable", kind = "rotary", address = "A",
                direction = new[] { 1, 0, 0 }, min = -90, max = 90 },
            new { id = "Part", parent = "Tilt", kind = "workpiece", number = 1, spindleAxis = "Tilt" }
        },
        submachines = new[] { new { id = "Mounted", toolNode = "Tool", workpieceNode = "Part", channel = 1 } },
        equipment = new[] { new { connector = "Seat", selector = "TableSelector", emptyNode = "BareSeat",
            activeNode = active, branches = new[] { "RotaryTable" } } }
    });

    private static XElement Child(XElement element, string id) =>
        element.Elements("SCType").Single(child => (string?)child.Attribute("ID") == id);

    private static string? Value(XElement element) => (string?)element.Attribute("DefaultValue");
}
