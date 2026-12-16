using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveSwissProjectionTests
{
    [Theory]
    [InlineData("main", "MainAxialTools", "MainSpindle", 1, -4, -2, -6)]
    [InlineData("sub", "SubAxialTools", "SubSpindle", 2, -2, -4, 6)]
    public async Task ExportsExplicitSchemeWithAuthoredSwissChannels(string side, string block, string spindle,
        int channel, double x, double y, double z)
    {
        var definition = Input(side, spindle, channel);
        var projected = ArchiveGraph.ProjectSwissScheme(definition);
        var tree = KinematicTree.ForPreview(projected);
        var tool = tree.Nodes.Single(node => node.Id == "AxialToolsTool3");
        Assert.Equal(block, tool.Parent);
        Assert.Equal(new[] { x, y, z }, tool.Origin);
        Assert.Equal(33, tool.Number);
        Assert.Equal(channel, tool.Channel);
        Assert.Equal(channel == 1 ? "AxisZ1" : "AxisZ2", tool.FeedAxes["zAxis"]);
        var b = tree.Nodes.Single(node => node.Id == "AxisB");
        Assert.Equal(new double[] { 1, 2, 3 }, b.Origin);
        Assert.Equal("Manual", b.Control);
        Assert.True(b.HasBrake);
        Assert.Equal(0.5, b.Increment);
        Assert.Equal("Y1", tree.Nodes.Single(node => node.Id == "AxisX1").Address);
        Assert.Equal("X1", tree.Nodes.Single(node => node.Id == "AxisY1").Address);
        Assert.Equal(-1d, tree.Nodes.Single(node => node.Id == "AxisC2").Scale);

        using var created = JsonDocument.Parse(await OsdTools.CreateMmaProject(default, definition, includeScheme: true));
        string path = created.RootElement.GetProperty("path").GetString()!;
        try
        {
            var scheme = XElement.Load(created.RootElement.GetProperty("scheme").GetProperty("path").GetString()!);
            Assert.Equal("SwissType2FBMachineToExplicitTree",
                created.RootElement.GetProperty("scheme").GetProperty("archiveProjection").GetString());
            var machine = Assert.Single(scheme.Elements("SCType"), element => element.Element("Schema") != null);
            Assert.Equal("AbstractMachine", (string?)machine.Attribute("Type"));
            var slot = Assert.Single(machine.Element("Schema")!.Descendants("SCType"), element =>
                (string?)element.Attribute("ID") == "AxialToolsTool3");
            Assert.Equal(block, (string?)slot.Parent!.Attribute("ID"));
            var setup = Assert.Single(machine.Element("SubMachinesList")!.Elements("SCType"));
            Assert.Equal("CustomSwiss", (string?)setup.Attribute("ID"));
            Assert.Equal(spindle, (string?)setup.Element("WrkNode")!.Attribute("DefaultValue"));
            Assert.Equal(channel.ToString(System.Globalization.CultureInfo.InvariantCulture),
                (string?)setup.Element("Channel")!.Attribute("DefaultValue"));
            Assert.Equal("AxisY1", (string?)setup.Element("XAxisID")!.Attribute("DefaultValue"));
            Assert.Equal("True", (string?)machine.Descendants("SetMachineStateFlags").Single().Attribute("DefaultValue"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void RequiresObservedChannelsWhenReplacingInheritedSwissScheme()
    {
        var source = System.Text.Json.Nodes.JsonNode.Parse(Input("sub", "SubSpindle", 2).GetRawText())!.AsObject();
        source.Remove("submachines");
        var error = Assert.Throws<McpException>(() => ArchiveGraph.ProjectSwissScheme(JsonSerializer.SerializeToElement(source)));
        Assert.Contains("nonempty submachines", error.Message);
    }

    private static JsonElement Input(string side, string spindle, int channel) =>
        JsonSerializer.Deserialize<JsonElement>("""
            {"name":"Observed Swiss geometry","swiss":{
              "layout":"JSL","axialSide":"SIDE","maxD":30,"maxZ":100,"thickness":16,"bCenter":[1,2,3],
              "axes":{"X1":{"min":-10,"max":10},"Y1":{"min":-10,"max":10},
                      "X2":{"min":-10,"max":10},"Z1":{"min":-10,"max":10},"C1":{"min":-180,"max":180},
                      "Z2":{"min":0,"max":100},"C2":{"min":-180,"max":180},
                      "B":{"min":0,"max":90,"control":"Manual","increment":0.5,"hasBrake":true}},
              "tools":[{"group":"AxialTools","slot":3,"number":33,"origin":[2,4,6]}]},
             "toolChange":{"positions":{"X1":0,"Y1":0}},
             "machineSettings":{"toolFrame":{"machineStateFlags":true}},
             "submachines":[{"id":"CustomSwiss","channel":CHANNEL,"toolNode":"AxialToolsTool3",
                             "workpieceNode":"SPINDLE","xAxis":"AxisY1","yAxis":"AxisX1"}]}
            """.Replace("SIDE", side, StringComparison.Ordinal)
                .Replace("SPINDLE", spindle, StringComparison.Ordinal)
                .Replace("CHANNEL", channel.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
}
