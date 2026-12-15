using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicDraftTests
{
    [Fact]
    public async Task ExportsAuthoredBranchesAndLocalImagesOverStdio()
    {
        using var sample = typeof(KinematicDraftTests).Assembly.GetManifestResourceStream("kinematics.split-head.json")!;
        var definition = JsonNode.Parse(sample)!;
        definition["submachines"]![0]!["approach"] = new JsonArray("C1", "Y1", "X1");
        definition["submachines"]![0]!["retract"] = new JsonArray("X1", "Y1");
        var source = Directory.CreateTempSubdirectory("mm-kinematic-sources-");
        try
        {
            void Bind(string id, byte[] bytes, bool empty, string frame = "local")
            {
                string path = Path.Combine(source.FullName, id + ".osd");
                File.WriteAllBytes(path, bytes);
                var node = definition["nodes"]!.AsArray().Single(n => n!["id"]!.GetValue<string>() == id)!;
                node["image"] = new JsonObject
                {
                    ["path"] = path, ["sha256"] = OsdTools.Hash(bytes), ["allowEmptyAxis"] = empty,
                    ["frame"] = frame
                };
            }
            byte[] empty = ServerTests.EmptyOsd();
            Bind("AxisY2", empty, true);
            byte[] model = SwissControlPreset.Resource("head.part-0001.osd",
                "5ac846f0b9f6a4f5469d4ffc3e95f62216b780b9d10a00596edb4dd8b8c8b2ed");
            Bind("AxisB", model, false);
            Bind("MovingHalf", model, false, "machineHome");
            Bind("FixedHalf", model, false, "machineDesign");
            await SwissNativeServer.Run(async call =>
            {
                var args = new JsonObject { ["definition"] = definition };
                var preview = await call("preview_machine_kinematics", args);
                var moving = preview["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "MovingHalf")!;
                Assert.Equal(14 + 5 * Math.Sqrt(3), (double)moving["coordinatesMm"]![0]!, 9);
                Assert.Equal(0, (double)moving["coordinatesMm"]![2]!, 9);

                args["createArchive"] = true;
                var draft = await call("create_kinematic_draft", args);
                Assert.Equal(9, (int)draft["axes"]!);
                Assert.Equal(3, (int)draft["submachines"]!);
                var xml = File.ReadAllBytes((string)draft["path"]!);
                Assert.Equal(OsdTools.Hash(xml), (string)draft["sourceSha256"]!);
                var root = XDocument.Load(new MemoryStream(xml)).Root!.Element("SCType")!;
                XElement Node(string id) => root.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == id);
                Assert.Equal("AbstractMachine", (string?)root.Attribute("Type"));
                Assert.Equal("LatheMilling", (string?)root.Element("Group")!.Attribute("DefaultValue"));
                Assert.Empty(root.Descendants("N"));
                Assert.Equal("7", (string?)Node("Socket7").Element("ToolNumber")!.Attribute("DefaultValue"));
                Assert.Equal("11", (string?)Node("Socket11").Element("ToolNumber")!.Attribute("DefaultValue"));
                Assert.Equal("12", (string?)Node("BackTool").Element("ToolNumber")!.Attribute("DefaultValue"));
                Assert.Equal("1", (string?)Node("BackTool").Element("Channel")!.Attribute("DefaultValue"));
                foreach (string spindle in new[] { "MainSpindle", "SubSpindle" })
                {
                    Assert.Null(Node(spindle).Element("Channel"));
                    Assert.Null(Node(spindle).Element("ToolNumber"));
                }
                Assert.Equal("1", (string?)Node("Back").Element("Channel")!.Attribute("DefaultValue"));
                Assert.DoesNotContain(root.Descendants("SCType"), e => (string?)e.Attribute("ID") == "MechanismType");
                Assert.Equal("AxisC1Pos", (string?)Node("MainSpindle").Element("SpindleParamID")!.Attribute("DefaultValue"));
                Assert.Equal("AxisC2Pos", (string?)Node("SubSpindle").Element("SpindleParamID")!.Attribute("DefaultValue"));
                Assert.Equal("C1;Y1;X1", (string?)Node("FrontFixed").Element("ApproachRule")!.Attribute("DefaultValue"));
                Assert.Equal("X1;Y1", (string?)Node("FrontFixed").Element("ReturnRule")!.Attribute("DefaultValue"));
                Assert.Equal("False", (string?)Node("Socket7").Element("SupportedToolTypes")!.Element("MillTool")!.Attribute("DefaultValue"));
                Assert.Equal("True", (string?)Node("Socket11").Element("SupportedToolTypes")!.Element("MillTool")!.Attribute("DefaultValue"));
                Assert.Same(Node("AxisX1"), Node("AxisB").Parent);
                Assert.Same(Node("AxisX1"), Node("FixedHalf").Parent);
                Assert.Same(Node("AxisB"), Node("MovingHalf").Parent);
                Assert.Equal("Manual", (string?)Node("AxisBPos").Element("AxisControl")!.Attribute("DefaultValue"));
                Assert.Equal("AxisBPos", (string?)Node("AxisB").Element("ParameterName")!.Attribute("DefaultValue"));
                Assert.Equal("Socket11", (string?)Node("FrontManual").Element("ToolNode")!.Attribute("DefaultValue"));
                Assert.Equal("-90", (string?)Node("AxisB").Element("Matrix")!.Elements().First().Attribute("DefaultValue"));
                string folder = Path.Combine((string)draft["folder"]!, "Images");
                Assert.Equal(empty, File.ReadAllBytes(Path.Combine(folder, "AxisY2.osd")));
                var placed = File.ReadAllBytes(Path.Combine(folder, "AxisB.osd"));
                var matrix = OsdExchange.Read(placed, default, out _).matrixRowMajor;
                var restored = KinematicPoses.Multiply(KinematicXml.Basis(
                    KinematicTree.Parse(System.Text.Json.JsonSerializer.SerializeToElement(definition))
                        .Nodes.Single(n => n.Id == "AxisB")), matrix);
                Assert.Equal(OsdExchange.Read(model, default, out _).matrixRowMajor, restored);

                // In the specified assembly pose both halves must retain their source placement.
                double[] original = OsdExchange.Read(model, default, out _).matrixRowMajor;
                var home = moving["worldMatrix"]!.AsArray().Select(v => (double)v!).ToArray();
                double[] design = [1,0,0,0, 0,1,0,-6, 0,0,1,0, 0,0,0,1];
                foreach (var (part, world) in new[] { ("MovingHalf", home), ("FixedHalf", design) })
                {
                    var osd = File.ReadAllBytes(Path.Combine(folder, part + ".osd"));
                    var pose = OsdExchange.Read(osd, default, out _).matrixRowMajor;
                    var assembly = KinematicPoses.Multiply(world, pose);
                    for (int i = 0; i < 16; i++) Assert.Equal(original[i], assembly[i], 9);
                }

                var archive = draft["archive"]!;
                string path = (string)archive["path"]!;
                Assert.Equal(OsdTools.Hash(File.ReadAllBytes(path)), (string)archive["sha256"]!);
                using var zip = ZipFile.OpenRead(path);
                Assert.Equal(5, (int)archive["fileCount"]!);
                Assert.Equal(5, zip.Entries.Count);
                void CheckEntry(string name, byte[] expected)
                {
                    using var reader = zip.GetEntry(name)!.Open();
                    using var content = new MemoryStream();
                    reader.CopyTo(content);
                    Assert.Equal(expected, content.ToArray());
                }
                CheckEntry((string)draft["id"]! + ".xml", xml);
                foreach (var part in new[] { "AxisY2", "AxisB", "FixedHalf", "MovingHalf" })
                    CheckEntry("Images/" + part + ".osd", File.ReadAllBytes(Path.Combine(folder, part + ".osd")));
            });
        }
        finally { source.Delete(true); }
    }
}
