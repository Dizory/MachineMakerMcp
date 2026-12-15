using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicNestedEquipmentTests
{
    [Theory]
    [InlineData(false, "Table", "Chuck", "ChuckBody")]
    [InlineData(true, "Table", "Vise", "Vise")]
    [InlineData(false, "Table", "BareTable", null)]
    [InlineData(true, "BareSeat", "Chuck", null)]
    public async Task NestedSelectorControlsPreviewAndCollisionCoverage(bool innerFirst,
        string outerActive, string innerActive, string? activeBody)
    {
        var directory = Directory.CreateTempSubdirectory("mm-nested-equipment-");
        string osdPath = Path.Combine(directory.FullName, "body.osd");
        try
        {
            double[][] points = [[0, 0, 0], [1, 0, 0], [0, 1, 0], [0, 0, 1]];
            int[][] faces = [[0, 2, 1], [0, 1, 3], [0, 3, 2], [1, 2, 3]];
            var triangles = faces.Select((face, i) =>
                new StepFacets.Triangle(51 + i, face, face.Select(index => points[index]).ToArray())).ToArray();
            byte[] osd = StepFacetImage.Encode(new([81, 82], 12, 100, triangles), default);
            await File.WriteAllBytesAsync(osdPath, osd);
            string digest = OsdTools.Hash(osd);
            var input = Fixture(innerFirst, outerActive, innerActive, osdPath, digest);

            var tree = KinematicTree.Parse(input);
            var xml = KinematicXml.Build(tree, input, "Mill", Guid.Empty);
            var schema = xml.Root!.Element("SCType")!.Element("Schema")!;
            var tableSelector = Child(Child(schema, "Seat"), "TableSelector");
            var table = Child(tableSelector, "Table");
            Assert.Equal(outerActive, (string?)tableSelector.Element("ActiveNode")!.Attribute("DefaultValue"));
            Assert.Equal("TMachineEquipmentBaseNode", (string?)table.Attribute("Type"));
            Assert.Equal("True", (string?)table.Attribute("IsMechanismSelectorConnector"));
            var fixtureSelector = Child(table, "FixtureSelector");
            Assert.Equal(innerActive, (string?)fixtureSelector.Element("ActiveNode")!.Attribute("DefaultValue"));
            Assert.NotNull(Child(Child(fixtureSelector, "Chuck"), "ChuckBody").Element("ImageFile"));
            Assert.NotNull(Child(fixtureSelector, "Vise").Element("ImageFile"));

            using var preview = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(input));
            var nodes = preview.RootElement.GetProperty("nodes").EnumerateArray()
                .ToDictionary(node => node.GetProperty("id").GetString()!);
            Assert.Equal(outerActive == "Table", nodes["Table"].GetProperty("active").GetBoolean());
            Assert.Equal(activeBody == "ChuckBody", nodes["ChuckBody"].GetProperty("active").GetBoolean());
            Assert.Equal(activeBody == "Vise", nodes["Vise"].GetProperty("active").GetBoolean());
            Assert.Equal(new[] { 12d, 4d, 9d },
                nodes["ChuckBody"].GetProperty("coordinatesMm").EnumerateArray().Select(value => value.GetDouble()));

            using var samples = JsonDocument.Parse("[{}]");
            using var scan = JsonDocument.Parse(await OsdTools.CheckKinematicCollisions(input, [], samples.RootElement));
            var report = scan.RootElement;
            string[] expected = activeBody is null ? ["Reference"] : [activeBody, "Reference"];
            Assert.Equal(expected.Length, report.GetProperty("activeImages").GetInt32());
            Assert.Equal(expected.Order(), report.GetProperty("missingChNodes").EnumerateArray()
                .Select(node => node.GetString()!).Order());
            Assert.Equal(expected.Length - 1, report.GetProperty("pairs").GetProperty("excluded").GetInt32());
            Assert.False(report.GetProperty("coverageComplete").GetBoolean());

            string inactiveBody = activeBody == "ChuckBody" ? "Vise" : "ChuckBody";
            string chPath = Path.ChangeExtension(osdPath, ".ch");
            var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.CheckKinematicPath(input,
                new(inactiveBody, chPath, digest), new("Reference", chPath, digest), samples.RootElement));
            Assert.Equal("KINEMATIC_PATH_BODY_INACTIVE", error.Message);
        }
        finally
        {
            File.Delete(osdPath);
            directory.Delete();
        }
    }

    private static JsonElement Fixture(bool innerFirst, string outerActive, string innerActive,
        string osdPath, string digest)
    {
        var input = JsonNode.Parse("""
            {"name":"Nested equipment","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Seat","parent":"Base","kind":"fixed","origin":[12,0,0]},
              {"id":"Table","parent":"Seat","kind":"fixed","origin":[0,4,0]},
              {"id":"Chuck","parent":"Table","kind":"fixed","origin":[0,0,9]},
              {"id":"ChuckBody","parent":"Chuck","kind":"fixed"},
              {"id":"Vise","parent":"Table","kind":"fixed"},
              {"id":"Reference","parent":"Base","kind":"fixed"}
            ],"collisionPairs":[{"node1":"Seat","withChildren1":true,"node2":"Reference"}]}
            """)!;
        foreach (var node in input["nodes"]!.AsArray())
            if ((string?)node!["id"] is "ChuckBody" or "Vise" or "Reference")
                node["image"] = new JsonObject { ["path"] = osdPath, ["sha256"] = digest };

        var outer = Equipment("Seat", "TableSelector", "BareSeat", outerActive, "Table");
        var inner = Equipment("Table", "FixtureSelector", "BareTable", innerActive, "Chuck", "Vise");
        input["equipment"] = innerFirst ? new JsonArray(inner, outer) : new JsonArray(outer, inner);
        return JsonSerializer.SerializeToElement(input);
    }

    private static JsonObject Equipment(string connector, string selector, string empty, string active, params string[] branches) =>
        new()
        {
            ["connector"] = connector, ["selector"] = selector, ["emptyNode"] = empty, ["activeNode"] = active,
            ["branches"] = JsonSerializer.SerializeToNode(branches)
        };

    private static XElement Child(XElement element, string id) =>
        element.Elements("SCType").Single(child => (string?)child.Attribute("ID") == id);
}
