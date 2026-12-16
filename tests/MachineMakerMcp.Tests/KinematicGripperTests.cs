using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp.Tests;

public sealed class KinematicGripperTests
{
    [Fact]
    public async Task GripperExportsClampAndRebuildsSymmetricJawsFromRecipe()
    {
        using var spec = JsonDocument.Parse("""
            {"id":"Grip","address":"GripOpen","travel":12,"closedGap":4,
             "jawSize":[8,6,16],"tcp":{"number":7,"origin":[0,0,17]},"clampId":3}
            """);
        using var generated = JsonDocument.Parse(await OsdTools.GenerateParallelGripper(spec.RootElement));
        var root = generated.RootElement;
        var tree = KinematicTree.ForPreview(root.GetProperty("definition"), out var xml);
        var jaw = tree.Nodes.Single(node => node.Id == "GripJaw1");
        try
        {
            var group = xml.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == "GripJaw1Pos").Element("Group");
            Assert.Equal("True", (string?)group?.Attribute("IsClamp"));
            Assert.Equal("3", (string?)group?.Attribute("DefaultClampID"));
            var holder = xml.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == "GripTcp");
            Assert.Equal("TToolHolderNode", (string?)holder.Attribute("Type"));
            Assert.Equal("True", (string?)holder.Element("SupportedToolTypes")?.Element("Gripper")?.Attribute("DefaultValue"));
            Assert.Equal("gripper", root.GetProperty("cellConnectors")[0].GetProperty("kind").GetString());
            CheckPose(tree, 18);

            using var draft = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(root.GetProperty("definition"), editorReady: true));
            string path = draft.RootElement.GetProperty("path").GetString()!;
            try
            {
                using var reopened = JsonDocument.Parse(await OsdTools.ReopenKinematicDraft(path,
                    draft.RootElement.GetProperty("sourceSha256").GetString()!));
                Assert.Equal(2, reopened.RootElement.GetProperty("report").GetProperty("images").GetInt32());
            }
            finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }

            var modules = JsonSerializer.SerializeToElement(new object[]
            {
                new
                {
                    @namespace = "gripper", definition = root.GetProperty("definition"),
                    connectors = root.GetProperty("cellConnectors"), addresses = new { GripOpen = "J" },
                    connection = new { host = "robot:Flange", mount = "Mount" }
                },
                new
                {
                    @namespace = "robot", addresses = new { },
                    definition = new { name = "Synthetic robot mount", nodes = new object[]
                    {
                        new { id = "Base", kind = "base" },
                        new { id = "Flange", kind = "fixed", parent = "Base", origin = new[] { 0, 0, 10 } }
                    } },
                    connectors = new[] { new { id = "Flange", node = "Flange", kind = "gripper", role = "out" } }
                }
            });
            var joined = KinematicTree.ForPreview(KinematicCell.Assemble("Test cell", "Milling", modules).Definition);
            Assert.Equal("gripper_GripJaw1", joined.Nodes.Single(node => node.Id == "gripper_GripJaw2").Drive!.Source);
            var joinedPose = KinematicPoses.Solve(joined, JsonSerializer.SerializeToElement(new { J = 12 }))
                .Single(pose => pose.Node.Id == "gripper_GripTcp");
            Assert.Equal(27, joinedPose.World[11], 8);

            var recipe = root.GetProperty("recipe");
            var edited = JsonNode.Parse(recipe.GetProperty("gripper").GetRawText())!.AsObject();
            edited["closedGap"] = 8;
            using var rebuilt = JsonDocument.Parse(await OsdTools.GenerateParallelGripper(
                JsonSerializer.SerializeToElement(edited), recipe.GetProperty("definition")));
            var changed = KinematicTree.ForPreview(rebuilt.RootElement.GetProperty("definition"));
            try { CheckPose(changed, 20); }
            finally { Directory.Delete(Path.GetDirectoryName(changed.Nodes.Single(n => n.Id == jaw.Id).Image!.Path)!, true); }
        }
        finally { Directory.Delete(Path.GetDirectoryName(jaw.Image!.Path)!, true); }

        static void CheckPose(KinematicTree model, double x)
        {
            var poses = KinematicPoses.Solve(model, JsonSerializer.SerializeToElement(new { GripOpen = 12 }))
                .ToDictionary(pose => pose.Node.Id, pose => pose.World);
            Assert.Equal(x, poses["GripJaw1"][3], 8);
            Assert.Equal(-x, poses["GripJaw2"][3], 8);
            Assert.Equal(17, poses["GripTcp"][11], 8);
        }
    }
}
