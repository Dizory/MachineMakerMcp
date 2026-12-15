using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicLatheConnectorsTests
{
    [Fact]
    public void MountingPlacesTheModuleBelowTheNativeSelectorAndKeepsTheLocalPose()
    {
        using var sample = JsonDocument.Parse("""
            {"name":"Lathe","group":"MillTurn","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Spindle","kind":"rotary","address":"C","parent":"Base","direction":[0,1,0],"min":-180,"max":180},
              {"id":"Chuck","kind":"fixed","parent":"Base","origin":[0,0,9]}],
             "latheConnectors":[{"id":"Seat","owner":"Spindle","kind":"mainChuck","origin":[0,0,5]}]}
            """);
        var request = JsonSerializer.SerializeToElement(new { kind = "chuck", node = "Chuck", mount = true });
        var result = KinematicLatheAttachment.Prepare(sample.RootElement, default, request);
        Assert.False(result.NativeConnector!.Empty);
        var tree = KinematicTree.ForPreview(result.Definition, out var xml);
        Assert.Equal("Seat", tree.Nodes.Single(n => n.Id == "Chuck").Parent);
        Assert.False(tree.Equipment.IsInactive("Chuck"));
        var connector = xml.Descendants().Single(KinematicLatheConnectors.IsNativeConnector);
        var selector = connector.Elements().Single(e => (string?)e.Attribute("Type") == "TCaseNode");
        Assert.Equal("Chuck", (string?)selector.Element("ActiveNode")!.Attribute("DefaultValue"));
        Assert.Equal("Chuck", (string?)selector.Elements().Single(e =>
            (string?)e.Attribute("Type") == "TMachineEquipmentBaseNode").Attribute("ID"));
        var pose = KinematicClones.Matrix(connector);
        Assert.Equal(5, pose[11], 8);
        Assert.Equal(1, pose[10], 8);
        Assert.Throws<McpException>(() => KinematicLatheAttachment.Prepare(result.Definition, default, request));
    }

    [Fact]
    public void AddsNativeConnectorsAndEditsOnlyTheSelectedOwnerAndProperties()
    {
        using var source = JsonDocument.Parse("""
            {"name":"Lathe","group":"MillTurn","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Bed","kind":"fixed","parent":"Base"},
              {"id":"Rail","kind":"fixed","parent":"Bed"},
              {"id":"Module","kind":"fixed","parent":"Base"}],
             "latheConnectors":[
              {"id":"Install","owner":"Base","kind":"mainChuck","origin":[18,0,3],"fixedLocation":true},
              {"id":"Install","owner":"Schema/Bed/Rail","kind":"turret","rotation":[0,0,90],"calibrated":true}]}
            """);
        var tree = KinematicTree.ForPreview(source.RootElement, out var xml);
        var machine = xml.Root!.Element("SCType")!;
        var ports = KinematicLatheConnectors.Describe(machine);
        var chuck = Assert.Single(ports, port => port.Kind == "mainChuck");
        var turret = Assert.Single(ports, port => port.Kind == "turret");
        Assert.Equal("Schema", chuck.Owner);
        Assert.Equal("Schema/Bed/Rail", turret.Owner);
        Assert.All(ports, port => Assert.True(port.Empty));
        Assert.Equal(new double[] { 18, 0, 3 }, chuck.Origin);
        Assert.Equal(new double[] { 0, 0, 90 }, turret.Rotation);
        Assert.True(chuck.MechanismSelector);
        Assert.False(turret.MechanismSelector);
        Assert.True(chuck.FixedLocation);
        Assert.True(turret.Calibrated);
        Assert.DoesNotContain(tree.Nodes, node => node.Id == "Install");
        var typedNodes = machine.Descendants().Where(KinematicLatheConnectors.IsNativeConnector).ToArray();
        Assert.Equal("True", (string?)typedNodes.Single(node => node.Parent!.Name == "Schema")
            .Attribute("IsChuckConnectorNode"));
        Assert.Equal("True", (string?)typedNodes.Single(node => (string?)node.Parent!.Attribute("ID") == "Rail")
            .Attribute("IsTurretHeadConnectorNode"));

        using var edit = JsonDocument.Parse("""
            [{"id":"Install","owner":"Rail","caption":"Tool-side connector","origin":[0,6,0],"calibrated":false},
             {"id":"Install","owner":"Schema","kind":"subChuck","caption":"Secondary sub chuck connector"}]
            """);
        KinematicLatheConnectors.Apply(machine, edit.RootElement);
        var updated = KinematicLatheConnectors.Describe(machine);
        Assert.Equal("subChuck", updated.Single(port => port.Owner == "Schema").Kind);
        Assert.Equal(chuck.Matrix, updated.Single(port => port.Owner == "Schema").Matrix);
        var updatedTurret = updated.Single(port => port.Kind == "turret");
        Assert.False(updatedTurret.Calibrated);
        Assert.Equal(new double[] { 0, 6, 0 }, updatedTurret.Origin);
        Assert.Equal(new double[] { 0, 0, 90 }, updatedTurret.Rotation);
        using var invalid = JsonDocument.Parse("""[{"id":"Install","owner":"Schema","caption":"Main and sub"}]""");
        Assert.Throws<McpException>(() => KinematicLatheConnectors.Apply(machine, invalid.RootElement));

        using var request = JsonDocument.Parse("""{"node":"Module","kind":"chuck"}""");
        var picked = KinematicLatheAttachment.Prepare(source.RootElement, default, request.RootElement);
        Assert.NotNull(picked.NativeConnector);
        Assert.Equal("Install", picked.Connector);
        Assert.False(picked.AlreadyAttached);
        Assert.Equal(source.RootElement.GetRawText(), picked.Definition.GetRawText());

        var occupied = typedNodes.Single(node => node.Parent!.Name == "Schema");
        occupied.Add(new XElement("SCType", new XAttribute("ID", "Connected"),
            new XAttribute("Type", "TMachineEquipmentBaseNode"),
            new XElement("SCType", new XAttribute("ID", "MechanismType"), new XAttribute("Type", "String"),
                new XAttribute("DefaultValue", "MachineEquipment"))));
        Assert.False(KinematicLatheConnectors.Describe(machine).Single(port => port.Kind == "subChuck").Empty);
    }
}
