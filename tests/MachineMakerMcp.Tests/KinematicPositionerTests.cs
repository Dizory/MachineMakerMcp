using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicPositionerTests
{
    [Fact]
    public async Task ReopensNativeSingleRotaryTableWithImageOnItsJoint()
    {
        using var setup = JsonDocument.Parse("""
            {"native":true,"dimensions":{"baseSize":[80,80,40],"tableDiameter":65,"tableThickness":10},
             "table":{"address":"C","direction":[0,1,0],"min":-180,"max":180},"holder":{"number":1}}
            """);
        using var generated = JsonDocument.Parse(OsdTools.GenerateWorkpiecePositioner(setup.RootElement));
        var result = generated.RootElement;
        try
        {
            var definition = result.GetProperty("draftArguments").GetProperty("definition");
            var tree = KinematicTree.ForPreview(definition, out var xml);
            var table = tree.Nodes.Single(node => node.Id == "PositionerTable");
            var image = OsdExchange.Read(File.ReadAllBytes(table.Image!.Path), CancellationToken.None, out _);
            Assert.Equal(0, image.min![1]);
            Assert.Equal(10, image.max![1]);
            var mechanism = xml.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == "Positioner");
            Assert.Equal("RotaryTable1Axis", (string?)mechanism.Elements("SCType").Single(e =>
                (string?)e.Attribute("ID") == "MechanismType").Attribute("DefaultValue"));
            using var draft = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(definition, editorReady: true));
            string path = draft.RootElement.GetProperty("path").GetString()!;
            try
            {
                using var reopened = JsonDocument.Parse(await OsdTools.ReopenKinematicDraft(path,
                    draft.RootElement.GetProperty("sourceSha256").GetString()!));
                Assert.Equal(2, reopened.RootElement.GetProperty("report").GetProperty("images").GetInt32());
            }
            finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
        }
        finally { Directory.Delete(result.GetProperty("folder").GetString()!, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildsRemovablePositionerOnRotaryParentWithTwoWorkingAxes(bool native)
    {
        using var machine = JsonDocument.Parse("""
            {"name":"Synthetic fixture","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Pivot","kind":"rotary","parent":"Base","address":"Q","direction":[0,1,0],
               "unlimited":true,"origin":[100,0,0]},
              {"id":"Slide","kind":"linear","parent":"Base","address":"X","direction":[1,0,0],"min":0,"max":200},
              {"id":"Head","kind":"tool","parent":"Slide","number":1}
            ]}
            """);
        using var setup = JsonDocument.Parse("""
            {"dimensions":{"baseSize":[200,100,20],"tableDiameter":60,"tableThickness":10,
                           "cradleSize":[140,80,40],"cradleWallThickness":10},
             "cradle":{"address":"A","origin":[0,0,50],"min":-45,"max":90},
             "table":{"address":"C","origin":[0,0,-15],"unlimited":true},
             "holder":{"number":3,"origin":[2,0,3],"rotation":[0,90,0],"defaultClampId":7},
             "submachine":{"toolNode":"Head","xAxis":"Slide"}}
            """);
        var input = JsonNode.Parse(setup.RootElement.GetRawText())!.AsObject();
        input["native"] = native;
        using var generated = JsonDocument.Parse(OsdTools.GenerateWorkpiecePositioner(JsonSerializer.SerializeToElement(input),
            definition: machine.RootElement, parent: "Pivot", origin: [10, 0, 20], rotation: [0, 0, 90], removable: true));
        var result = generated.RootElement;
        string folder = result.GetProperty("folder").GetString()!;
        try
        {
            var definition = result.GetProperty("draftArguments").GetProperty("definition");
            var tree = KinematicTree.ForPreview(definition, out var xml);
            var command = JsonSerializer.SerializeToElement(new { Q = 90, A = 90, C = 90 });
            var holder = KinematicPoses.Solve(tree, command).Single(p => p.Node.Id == "PositionerWorkpiece");
            Assert.Equal(3, holder.Node.Number);
            Assert.Equal(172, holder.World[3], 8);
            Assert.Equal(0, holder.World[7], 8);
            Assert.Equal(-8, holder.World[11], 8);
            Assert.Equal(1, holder.World[2], 8);
            Assert.Equal(0, holder.World[6], 8);
            Assert.Equal(0, holder.World[10], 8);
            var outsideTravel = JsonSerializer.SerializeToElement(new { A = 91 });
            Assert.Throws<McpException>(() => KinematicPoses.Solve(tree, outsideTravel).ToArray());

            XElement Node(string id) => xml.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == id);
            string? Value(string id, string field) => (string?)Node(id).Element(field)?.Attribute("DefaultValue");
            Assert.Equal("TWorkpieceHolderNode", (string?)Node("PositionerWorkpiece").Attribute("Type"));
            Assert.Equal("7", Value("PositionerWorkpiece", "DefaultClampID"));
            Assert.Equal("-45", Value("PositionerCradlePos", "Min"));
            Assert.Null(Value("PositionerTablePos", "Max"));
            Assert.Equal("PositionerCradle", Value("PositionerSetup", "R1AxisID"));
            Assert.Equal("PositionerTable", Value("PositionerSetup", "R2AxisID"));
            Assert.Equal("Slide", Value("PositionerSetup", "XAxisID"));
            Assert.Equal("Positioner", Value("PositionerSelector", "ActiveNode"));
            Assert.Same(Node("Pivot"), Node("PositionerMount").Parent);
            Assert.Same(Node("PositionerSelector"), Node("Positioner").Parent);
            if (native)
            {
                Assert.Equal("RotaryTable2Axes", (string?)Node("Positioner").Elements("SCType").Single(node =>
                    (string?)node.Attribute("ID") == "MechanismType").Attribute("DefaultValue"));
                Assert.Same(Node("PositionerTable"), Node("ConnectorBlockPositionerWorkpiece").Parent);
                Assert.Same(Node("ConnectorBlockPositionerWorkpiece"), Node("PositionerWorkpiece").Parent);
                using var draft = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(definition, editorReady: true));
                string path = draft.RootElement.GetProperty("path").GetString()!;
                try
                {
                    using var reopened = JsonDocument.Parse(await OsdTools.ReopenKinematicDraft(path,
                        draft.RootElement.GetProperty("sourceSha256").GetString()!));
                    Assert.Equal(3, reopened.RootElement.GetProperty("report").GetProperty("images").GetInt32());
                }
                finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
            }

            var off = JsonNode.Parse(definition.GetRawText())!;
            off["equipment"]![0]!["activeNode"] = "PositionerEmpty";
            var inactive = KinematicTree.ForPreview(off.Deserialize<JsonElement>());
            Assert.True(inactive.Equipment.IsInactive(holder.Node.Id));
            Assert.False(inactive.Equipment.IsInactive("Slide"));

            Assert.Equal(3, result.GetProperty("models").GetArrayLength());
            var expected = new[] { ("Positioner", 0d, 20d), ("PositionerCradle", -40d, 0d),
                native ? ("PositionerTable", 0d, 10d) : ("PositionerFace", -10d, 0d) };
            foreach (var (id, minZ, maxZ) in expected)
            {
                var image = Assert.IsType<KinematicImage>(tree.Nodes.Single(node => node.Id == id).Image);
                byte[] bytes = File.ReadAllBytes(image.Path);
                Assert.Equal(image.Sha256, OsdTools.Hash(bytes));
                Assert.Equal(@$"Images\{id}.osd", Value(id, "ImageFile"));
                var mesh = OsdMesh.Decode(bytes, false, CancellationToken.None);
                Assert.Equal(minZ, mesh.Vertices.Min(p => p[2]), 6);
                Assert.Equal(maxZ, mesh.Vertices.Max(p => p[2]), 6);
            }
        }
        finally
        {
            foreach (var model in result.GetProperty("models").EnumerateArray())
                File.Delete(model.GetProperty("path").GetString()!);
            Directory.Delete(folder);
        }
    }
}
