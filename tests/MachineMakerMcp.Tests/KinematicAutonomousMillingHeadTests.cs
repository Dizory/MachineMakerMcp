using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicAutonomousMillingHeadTests
{
    private const string Selection = "Autonomous/MachineEquipment_multi_tool_head";

    [Fact]
    public async Task BuildsMultiToolMillingTemplateFromMeasuredModulesAndWritesRequestedBodies()
    {
        using var catalog = JsonDocument.Parse(OsdTools.InspectStandardTemplate());
        var milling = catalog.RootElement.GetProperty("standaloneRoutes").GetProperty("milling");
        Assert.Equal(12, milling.GetProperty("layoutIds").GetArrayLength());
        Assert.Equal(Selection, milling.GetProperty("multiToolTemplate").GetProperty("id").GetString());
        using var entry = JsonDocument.Parse(OsdTools.InspectStandardTemplate(Selection));
        Assert.False(entry.RootElement.GetProperty("multiToolMillingSetup").GetProperty("parametric").GetBoolean());
        Assert.Equal(JsonValueKind.Null, entry.RootElement.GetProperty("definition").ValueKind);

        using var setup = JsonDocument.Parse("""
            {
              "layout":"MillMachine_3d_Y_Tool_ZX_Workpiece",
              "head":{"origin":[10,0,0],"body":{"size":[30,20,10]},"modules":[
                {"id":"FixedSide","sockets":[{"id":"FixedTool","number":11,"origin":[0,-10,8]}]},
                {"id":"TiltSide","origin":[0,10,0],
                 "tilt":{"id":"Pivot","address":"B","direction":[0,1,0],"min":0,"max":90},
                 "body":{"size":[8,6,4]},"sockets":[{"id":"TiltTool","number":19,"origin":[0,0,10]}]}
              ]},
              "overlay":{"nodes":[{"id":"AxisY","min":-120,"max":120}]}
            }
            """);
        using var inspection = JsonDocument.Parse(OsdTools.InspectStandardTemplate(Selection, name: "Mill with head",
            setup: setup.RootElement));
        var result = inspection.RootElement;
        Assert.False(result.GetProperty("requiresInstalledDeclarations").GetBoolean());
        var tree = KinematicTree.ForPreview(result.GetProperty("definition"), out var xml);
        Assert.Equal("Milling", tree.Group);
        Assert.DoesNotContain(tree.Nodes, node => node.Id == "Tool" || node.Image != null);
        var nodes = tree.Nodes.ToDictionary(node => node.Id);
        Assert.Equal("AxisY", nodes["ToolMount"].Parent);
        Assert.Equal("AxisX", nodes["WPNode"].Parent);
        Assert.Equal(120, nodes["AxisY"].Max);
        Assert.Equal("ToolMount", nodes["MultiToolHeadMount"].Parent);
        Assert.Equal("MultiToolHead", nodes["MultiToolHeadBlock"].Parent);
        Assert.Equal("True", (string?)ById(xml, "MultiToolHeadBlock").Attribute("IsMultiToolBlockNode"));
        Assert.Equal("MultiToolHead", (string?)ById(ById(xml, "MultiToolHead"), "MechanismType").Attribute("DefaultValue"));

        var start = Pose(0);
        var tilted = Pose(90);
        Assert.Equal(start["FixedTool"], tilted["FixedTool"]);
        Assert.Equal(10, tilted["TiltTool"][3] - start["TiltTool"][3], 8);
        Assert.Equal(-10, tilted["TiltTool"][11] - start["TiltTool"][11], 8);

        var args = result.GetProperty("geometryArguments");
        using var geometry = JsonDocument.Parse(await OsdTools.GenerateMultiHead(args.GetProperty("definition"), args.GetProperty("head")));
        var generated = geometry.RootElement.GetProperty("definition");
        var models = KinematicTree.Parse(generated).Nodes.Where(node => node.Image != null).Select(node => node.Image!.Path).ToArray();
        try
        {
            Assert.Equal(2, models.Length);
            using var draft = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(generated, editorReady: true));
            string path = draft.RootElement.GetProperty("path").GetString()!;
            try
            {
                Assert.True(draft.RootElement.GetProperty("editorRoundTrip").GetProperty("contentHashVerified").GetBoolean());
                Assert.Equal(2, XDocument.Load(path).Descendants("ImageFile").Count());
            }
            finally { Directory.Delete(draft.RootElement.GetProperty("folder").GetString()!, recursive: true); }
        }
        finally
        {
            foreach (string model in models) File.Delete(model);
            foreach (string folder in models.Select(model => Path.GetDirectoryName(model)!).Distinct(StringComparer.OrdinalIgnoreCase))
                Directory.Delete(folder);
        }

        Dictionary<string, double[]> Pose(int angle) => KinematicPoses.Solve(tree,
            JsonSerializer.SerializeToElement(new { B = angle })).ToDictionary(pose => pose.Node.Id, pose => pose.World);
    }

    private static XElement ById(XContainer document, string id) =>
        document.Descendants("SCType").Single(node => (string?)node.Attribute("ID") == id);
}
