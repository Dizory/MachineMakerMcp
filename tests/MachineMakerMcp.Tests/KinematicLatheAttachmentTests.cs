using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicLatheAttachmentTests
{
    [Fact]
    public void AddsOnlyAnUnambiguousTypedBranchToAGeneratedLathe()
    {
        const string layout = "LatheMillingMachine_Dual_ZX_Turret_B_Sub_Spindle";
        var model = JsonNode.Parse(OsdTools.GenerateLatheLayout(layout))!["definition"]!.AsObject();
        var nodes = model["nodes"]!.AsArray();
        AddMount("ChuckModel", "Base");
        AddMount("TurretModel", "Base");
        AddMount("CFixture", "AxisC");
        AddMount("TurretOneFixture", "AxisT1");
        AddMount("TurretTwoFixture", "AxisT2");
        var original = JsonSerializer.SerializeToElement(model);
        using var sockets = JsonDocument.Parse("""
            [{"node":"CFixture","kind":"mainChuck"},{"node":"SubChuckMount","kind":"subChuck"},
             {"node":"TurretOneFixture","kind":"turret"},{"node":"TurretTwoFixture","kind":"turret"}]
            """);
        using var chuck = JsonDocument.Parse("""{"node":"ChuckModel","kind":"chuck"}""");
        var mounted = KinematicLatheAttachment.Prepare(original, sockets.RootElement, chuck.RootElement);
        Assert.Equal("CFixture", mounted.Connector);
        Assert.NotNull(mounted.SelectionHint);
        var tree = KinematicTree.ForPreview(mounted.Definition);
        Assert.Equal("CFixture", tree.Nodes.Single(node => node.Id == "ChuckModel").Parent);
        Assert.Equal("SubChuckMount", tree.Nodes.Single(node => node.Id == "AxisC2").Parent);
        Assert.True(KinematicLatheAttachment.Prepare(mounted.Definition, sockets.RootElement, chuck.RootElement).AlreadyAttached);

        using var turret = JsonDocument.Parse("""{"node":"TurretModel","kind":"turret"}""");
        Assert.StartsWith("KINEMATIC_LATHE_ATTACHMENT_AMBIGUOUS", Assert.Throws<McpException>(() =>
            KinematicLatheAttachment.Prepare(mounted.Definition, sockets.RootElement, turret.RootElement)).Message);
        using var selected = JsonDocument.Parse("""{"node":"TurretModel","kind":"turret","connector":"TurretTwoFixture"}""");
        var attached = KinematicLatheAttachment.Prepare(mounted.Definition, sockets.RootElement, selected.RootElement);
        Assert.Equal("TurretTwoFixture", KinematicTree.ForPreview(attached.Definition).Nodes
            .Single(node => node.Id == "TurretModel").Parent);

        void AddMount(string id, string parent) => nodes.Add(new JsonObject
        {
            ["id"] = id, ["parent"] = parent, ["kind"] = "fixed"
        });
    }
}
