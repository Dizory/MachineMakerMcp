using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicLatheGeometryTests
{
    [Fact]
    public async Task DualLatheCreatesLocalModelsAndAnIndependentArchiveOverStdio()
    {
        await SwissNativeServer.Run(async call =>
        {
            var generated = await call("generate_lathe_geometry", new JsonObject
            {
                ["name"] = "Synthetic dual lathe",
                ["layout"] = "LatheMillingMachine_Dual_ZX_Turret_B_Sub_Spindle",
                ["dimensions"] = new JsonObject { ["centerDistance"] = 900, ["stations"] = 5, ["chuckDiameter"] = 220 },
                ["axes"] = new JsonObject { ["X1"] = new JsonObject { ["max"] = 85 } }
            });
            var draft = generated["draftArguments"]!;
            var tree = KinematicTree.ForPreview(draft["definition"].Deserialize<JsonElement>());
            Assert.Equal(85, tree.Nodes.Single(n => n.Id == "AxisX1").Max);
            Assert.Equal(10, tree.Nodes.Count(n => n.Kind == "tool"));
            var poses = KinematicPoses.Solve(tree, null).ToDictionary(p => p.Node.Id);
            Assert.Equal(900, poses["SubSpindle"].World[11], 8);
            Assert.Equal(-1, poses["SubSpindle"].World[10], 8);
            Assert.Equal(-poses["Turret1Tool1"].World[3], poses["Turret2Tool1"].World[3], 8);
            var expected = new[] { "Base", "MainChuckMount", "AxisC", "AxisC2", "AxisZB",
                "AxisZ1", "AxisX1", "AxisT1", "AxisZ2", "AxisX2", "AxisT2" };
            Assert.Equal(expected.Order(), tree.Nodes.Where(n => n.Image != null).Select(n => n.Id).Order());
            var main = generated["models"]!.AsArray().Single(n => (string?)n!["nodeId"] == "AxisC")!;
            Assert.Equal(110, (double)main["max"]![0]!, 5);
            draft["createArchive"] = true;
            var saved = await call("create_kinematic_draft", draft);
            var xml = XDocument.Load((string)saved["path"]!);
            Assert.Equal(expected.Length, xml.Descendants("ImageFile").Count());
            Assert.True(File.Exists((string)saved["archive"]!["path"]!));
            Assert.All(tree.Nodes.Where(n => n.Image != null), n =>
            {
                var image = n.Image!;
                Assert.Equal(image.Sha256, OsdTools.Hash(File.ReadAllBytes(image.Path)));
            });
        });
    }
}
