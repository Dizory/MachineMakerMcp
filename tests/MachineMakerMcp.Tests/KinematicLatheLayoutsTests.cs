using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class KinematicLatheLayoutsTests
{
    [Theory]
    [InlineData("ZX_Turret_B_Tailstock", false, false, false, false)]
    [InlineData("ZYX_Turret_B_Tailstock", true, false, false, false)]
    [InlineData("ZX_Turret_Mov_B_Tailstock", false, true, false, false)]
    [InlineData("ZYX_Turret_Mov_B_Tailstock", true, true, false, false)]
    [InlineData("ZX_Turret_B_Counter_spindle", false, false, true, false)]
    [InlineData("ZYX_Turret_B_Counter_spindle", true, false, true, false)]
    [InlineData("Dual_ZX_Turret_B_Sub_Spindle", false, false, true, true)]
    public void GeneratesEditableDefinitionsForTheNamedLatheLayouts(string suffix, bool hasY, bool hasQuill,
        bool hasSubSpindle, bool dual)
    {
        string id = "LatheMillingMachine_" + suffix;
        using var catalog = JsonDocument.Parse(OsdTools.GenerateLatheLayout());
        var layouts = catalog.RootElement.GetProperty("layouts");
        Assert.Equal(7, layouts.GetArrayLength());
        Assert.Contains(layouts.EnumerateArray(), layout => layout.GetProperty("id").GetString() == id);
        using var settings = JsonDocument.Parse("""
            {"axes":{"T2":{"home":1,"design":1,"scale":-1}},
             "turrets":{"T2":{"stations":4,"radius":25}},
             "origins":{"TurretMount2":[20,0,-200]},
             "rotations":{"TurretMount2":[0,0,90]}}
            """);
        using var generated = JsonDocument.Parse(OsdTools.GenerateLatheLayout(id, dual ? settings.RootElement : null));
        var definition = generated.RootElement.GetProperty("definition");
        var tree = KinematicTree.ForPreview(definition, out var xml);
        var nodes = tree.Nodes.ToDictionary(node => node.Id);
        var machine = xml.Root!.Element("SCType")!;

        Assert.Equal("MillTurn", tree.Group);
        Assert.Equal(hasY, nodes.ContainsKey("AxisY"));
        Assert.Equal(hasY ? "AxisY" : dual ? "AxisZ1" : "AxisZ", nodes[dual ? "AxisX1" : "AxisX"].Parent);
        Assert.Equal(hasQuill, nodes.ContainsKey("AxisL"));
        Assert.Equal("Base", nodes["AxisZB"].Parent);
        Assert.Equal(hasSubSpindle, nodes.ContainsKey("SubSpindle"));
        if (hasQuill)
        {
            Assert.Equal("AxisZB", nodes["AxisL"].Parent);
            Assert.Equal((-5d, 10d), (nodes["AxisL"].Min, nodes["AxisL"].Max));
        }
        if (hasSubSpindle)
        {
            Assert.Equal("AxisZB", nodes["SubChuckMount"].Parent);
            Assert.Equal(dual ? 100d : -300d, nodes["SubChuckMount"].Origin[2]);
            Assert.Equal("AxisC2", nodes["SubSpindle"].SpindleAxis);
        }
        Assert.Equal(dual ? 8 : hasSubSpindle ? 4 : 1, definition.GetProperty("submachines").GetArrayLength());
        Assert.Equal("DoNotUse", (string?)machine.Element("ToolChange")!.Element("Using")!.Attribute("DefaultValue"));
        Assert.Equal(12, nodes[dual ? "AxisT1" : "AxisT"].Stations);

        if (!dual) return;
        Assert.Equal(4, nodes["AxisT2"].Stations);
        Assert.Equal(2, nodes["AxisT2"].Channel);
        Assert.Equal(2d, nodes["Turret2Tool3"].ToolAxisValue);
        var atStation = JsonSerializer.SerializeToElement(new { X2 = 5, T2 = 2 });
        var pose = KinematicPoses.Solve(tree, atStation).Single(p => p.Node.Id == "Turret2Tool3");
        Assert.Equal(25d, pose.World[3], 8);
        Assert.Equal(-25d, pose.World[7], 8);
        Assert.Equal(-100d, pose.World[11], 8);
    }
}
