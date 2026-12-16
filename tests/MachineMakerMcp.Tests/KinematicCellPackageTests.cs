using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicCellPackageTests
{
    [Fact]
    public async Task ReopensNativeTurretConnectorAndEditsItsSelector()
    {
        JsonElement modules = Json("""
            [{"namespace":"lathe","addresses":{},"definition":{"name":"Turret assembly","group":"MillTurn",
              "nodes":[{"id":"Base","kind":"base"},{"id":"Carriage","parent":"Base","kind":"fixed"},
                {"id":"TurretMount","parent":"Carriage","kind":"fixed"},{"id":"Turret","parent":"TurretMount","kind":"fixed"}],
              "equipment":[{"connector":"TurretMount","selector":"TurretChoice","emptyNode":"Empty",
                "branches":["Turret"],"activeNode":"Turret"}],
              "latheConnectors":[{"id":"TurretMount","owner":"Schema/Carriage","kind":"turret","selector":"TurretChoice"},
                {"id":"ChuckDock","owner":"Schema","kind":"mainChuck","origin":[1,2,3]}]}}]
            """);
        var saved = Json(await OsdTools.SaveKinematicCell("Cell", "MillTurn", modules));
        string folder = saved.GetProperty("folder").GetString()!;
        try
        {
            var xml = XDocument.Load(saved.GetProperty("xmlPath").GetString()!);
            var machine = xml.Root!.Elements("SCType").Single(e => e.Element("Schema") != null);
            var connectors = KinematicLatheConnectors.Describe(machine).ToDictionary(port => port.Id);
            Assert.Equal("turret", connectors["lathe_TurretMount"].Kind);
            Assert.Equal("Schema/lathe_MountFrame/lathe_Base/lathe_Carriage", connectors["lathe_TurretMount"].Owner);
            Assert.False(connectors["lathe_TurretMount"].Empty);
            Assert.Equal(new double[] { 1, 2, 3 }, connectors["lathe_ChuckDock"].Origin);
            var opened = Json(await OsdTools.OpenKinematicCell(saved.GetProperty("path").GetString()!,
                saved.GetProperty("sourceSha256").GetString()!, equipmentSelections:
                Json("""[{"selector":"lathe:TurretChoice","activeNode":"Empty"}]""")));
            var tree = KinematicTree.ForPreview(opened.GetProperty("draftArguments").GetProperty("definition"), out var changed);
            Assert.True(tree.Equipment.IsInactive("lathe_Turret"));
            var selector = changed.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == "lathe_TurretChoice");
            Assert.Equal("lathe_Empty", (string?)selector.Element("ActiveNode")?.Attribute("DefaultValue"));
            Assert.Equal("True", (string?)selector.Parent!.Attribute("IsTurretHeadConnectorNode"));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task ReopensMovedCellWithHeadRailPositionerAndSwitchableFixture()
    {
        JsonElement bare = Json("""{"name":"Head","nodes":[{"id":"Base","kind":"base"}]}""");
        JsonElement head = Json(await OsdTools.GenerateMultiHead(bare, Json("""
            {"id":"Head","parent":"Base","removable":true,"modules":[
              {"id":"Tilt","tilt":{"id":"Pivot","address":"B","direction":[0,1,0],"min":0,"max":90},
               "body":{"size":[8,6,4],"center":[0,0,2]},
               "sockets":[{"id":"Tip","number":11,"origin":[0,0,8]}]}]}
            """)));
        JsonElement positioner = Json(OsdTools.GenerateWorkpiecePositioner(Json("""
            {"dimensions":{"baseSize":[80,80,40],"tableDiameter":65,"tableThickness":10},
             "table":{"address":"C","min":-180,"max":180},"holder":{"number":1}}
            """), removable: true));
        JsonElement fixture = Json("""
            {"name":"Fixture","nodes":[{"id":"Base","kind":"base"},
             {"id":"Mount","parent":"Base","kind":"fixed"},
             {"id":"Clamp","parent":"Mount","kind":"fixed","origin":[0,0,3]}],
             "equipment":[{"connector":"Mount","selector":"Choice","emptyNode":"Empty",
             "activeNode":"Clamp","branches":["Clamp"]}]}
            """);
        JsonElement rail = Json("""
            {"name":"Rail","nodes":[{"id":"Base","kind":"base"},
             {"id":"Travel","parent":"Base","kind":"linear","address":"X","direction":[1,0,0],"min":-100,"max":100},
             {"id":"Left","parent":"Travel","kind":"fixed","origin":[10,0,0]},
             {"id":"Right","parent":"Travel","kind":"fixed","origin":[40,0,0]},
             {"id":"TableDock","parent":"Base","kind":"fixed","origin":[0,20,0]},
             {"id":"FixtureDock","parent":"Base","kind":"fixed","origin":[0,0,20]}]}
            """);
        var modules = JsonSerializer.SerializeToElement(new object[]
        {
            new { @namespace = "head", definition = head.GetProperty("definition"), addresses = new { B = "B2" },
                connectors = head.GetProperty("cellConnectors"), connection = new { host = "rail:LeftHead", mount = "Mount" } },
            new { @namespace = "table", definition = positioner.GetProperty("draftArguments").GetProperty("definition"),
                addresses = new { C = "C2" }, connectors = positioner.GetProperty("cellConnectors"),
                connection = new { host = "rail:Table", mount = "Mount" } },
            new { @namespace = "fixture", definition = fixture, addresses = new { },
                connectors = Json("""[{"id":"Inlet","node":"Mount","kind":"fixture","role":"in"}]"""),
                connection = new { host = "rail:Fixture", mount = "Inlet" } },
            new { @namespace = "rail", definition = rail, addresses = new { X = "E1" }, connectors = Json("""
                [{"id":"LeftHead","node":"Left","kind":"head","role":"out"},
                 {"id":"RightHead","node":"Right","kind":"head","role":"out"},
                 {"id":"Table","node":"TableDock","kind":"positioner","role":"out"},
                 {"id":"Fixture","node":"FixtureDock","kind":"fixture","role":"out"}]
                """) }
        });
        JsonElement links = Json("""
            [{"kind":"toolFeed","tool":"head:Tip","axis":"rail:Travel","coordinate":"X"},
             {"kind":"setup","submachine":{"id":"FixtureSetup","channel":1,"toolNode":"head:Tip",
              "workpieceNode":"table:PositionerWorkpiece","xAxis":"rail:Travel"}}]
            """);
        string sourceHead = KinematicTree.Parse(head.GetProperty("definition")).Nodes.Single(node => node.Image != null).Image!.Path;
        string sourceTable = positioner.GetProperty("folder").GetString()!;
        string? published = null, republished = null;
        string destination = Directory.CreateTempSubdirectory("CellRoundTrip-").FullName;
        string relocated = Path.Combine(destination, "relocated");
        try
        {
            var saved = Json(await OsdTools.SaveKinematicCell("Cell", "Milling", modules, links));
            published = saved.GetProperty("folder").GetString()!;
            var xml = XDocument.Load(saved.GetProperty("xmlPath").GetString()!);
            Assert.DoesNotContain(xml.Descendants(), node => node.Value.Contains("LeftHead", StringComparison.Ordinal));
            Assert.Contains(xml.Descendants("SCType"), node => (string?)node.Attribute("ID") == "FixtureSetup");
            Assert.NotEqual(File.ReadAllBytes(Path.Combine(published, "head_Pivot.osd")),
                File.ReadAllBytes(Path.Combine(published, "Images", "head_Pivot.osd")));
            Directory.Move(published, relocated);
            published = null;
            File.Delete(sourceHead);
            Directory.Delete(sourceTable, recursive: true);

            string contract = Path.Combine(relocated, "cell.mm.json");
            string digest = saved.GetProperty("sourceSha256").GetString()!;
            var original = Json(await OsdTools.OpenKinematicCell(contract, digest));
            Assert.True(original.GetProperty("savedXmlVerified").GetBoolean());
            Check(original, 17, fixtureActive: true);
            await Assert.ThrowsAsync<McpException>(() => OsdTools.OpenKinematicCell(contract, digest,
                Json("""[{"namespace":"head","connection":{"host":"rail:Table","mount":"Mount"}}]""")));
            var changed = Json(await OsdTools.OpenKinematicCell(contract, digest,
                Json("""[{"namespace":"head","connection":{"host":"rail:RightHead","mount":"Mount"}}]"""),
                Json("""[{"selector":"fixture:Choice","activeNode":"Empty"}]"""),
                Json(links.GetRawText().Replace("coordinate\":\"X", "coordinate\":\"Y", StringComparison.Ordinal))));
            Check(changed, 47, fixtureActive: false, "yAxis");
            var save = changed.GetProperty("saveArguments");
            var next = Json(await OsdTools.SaveKinematicCell(save.GetProperty("name").GetString()!,
                save.GetProperty("group").GetString()!, save.GetProperty("modules"), save.GetProperty("links")));
            republished = next.GetProperty("folder").GetString()!;
            Check(Json(await OsdTools.OpenKinematicCell(next.GetProperty("path").GetString()!,
                next.GetProperty("sourceSha256").GetString()!)), 47, fixtureActive: false, "yAxis");

            string model = Path.Combine(relocated, "Images", "head_Pivot.osd");
            byte[] intact = File.ReadAllBytes(model);
            File.AppendAllText(model, " ");
            await Assert.ThrowsAsync<McpException>(() => OsdTools.OpenKinematicCell(contract, digest));
            File.WriteAllBytes(model, intact);
            File.AppendAllText(Path.Combine(relocated, "cell.xml"), " ");
            await Assert.ThrowsAsync<McpException>(() => OsdTools.OpenKinematicCell(contract, digest));
        }
        finally
        {
            foreach (string? folder in new[] { destination, published, republished, Path.GetDirectoryName(sourceHead), sourceTable })
                if (folder != null && Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    private static void Check(JsonElement output, double expectedX, bool fixtureActive, string feed = "xAxis")
    {
        var definition = output.GetProperty("draftArguments").GetProperty("definition");
        var tree = KinematicTree.ForPreview(definition);
        Assert.Equal("rail_Travel", tree.Nodes.Single(node => node.Id == "head_Tip").FeedAxes[feed]);
        Assert.Equal(!fixtureActive, tree.Equipment.IsInactive("fixture_Clamp"));
        Assert.False(tree.Equipment.IsInactive("table_Positioner"));
        var poses = KinematicPoses.Solve(tree, Json("""{"E1":7,"B2":90,"C2":30}""")).ToDictionary(p => p.Node.Id);
        Assert.Equal(expectedX + 8, poses["head_Tip"].World[3], 8);
        Assert.Equal(20, poses["table_PositionerWorkpiece"].World[7], 8);
        Assert.Equal("table_PositionerWorkpiece", definition.GetProperty("submachines")[0].GetProperty("workpieceNode").GetString());
    }

    private static JsonElement Json(string source) => JsonSerializer.Deserialize<JsonElement>(source);
}
