using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using ModelContextProtocol;
using static MachineMakerMcp.AssemblyTools;

namespace MachineMakerMcp.Tests;

public sealed class MillingReferenceTests
{
    // Reference pairs from anzory, Research PR #1 comments 7696807054 and 7696838427.
    // https://github.com/Dizory/MachineMaker19-Research/tree/4a480999ed6eb787ed86ad32a61ff995886802ee/contracts/layout
    private static readonly string[] Points =
    [
        """{"frame":"assembly-zero","units":"mm","spindleFace":[125,-40,525],"tableCenter":[-35,85,75]}""",
        """{"frame":"assembly-zero","units":"mm","spindleFace":[125,-60,480],"tableCenter":[-35,90,65]}"""
    ];

    private static readonly Assignment[] Bound =
    [
        new("", "images/head.osd", "Base"),
        new("/Items/0/Items/0", "images/slide.osd", "X"),
        new("/Items/0/Items/1", "images/slide.osd", "Z"),
        new("/Items/1", "images/head.osd", "Y"),
        new("/Items/1/Items/0/Items/0", "images/slide.osd", "Y"),
        new("/Items/2", "images/empty.osd", "X"),
        new("/Items/2/Items/0", "images/head.osd", "X"),
        new("/Items/3/Items/0", "images/head.osd", "Z")
    ];

    // Deliberately shuffled. Same file, different nodeId, target and pose.
    private static readonly Placement[] Source =
    [
        new("/Items/2/Items/0", [1, 0, 0, 11.25, 0, -1, 0, 18.75, 0, 0, -1, -1.5, 0, 0, 0, 1]),
        new("/Items/1", [-1, 0, 0, 20.125, 0, 1, 0, -8.25, 0, 0, -1, 2.75, 0, 0, 0, 1]),
        new("", [1, 0, 0, -5, 0, 0, -1, 6, 0, 1, 0, 9, 0, 0, 0, 1]),
        new("/Items/3/Items/0", [0, 0, 1, 7, 0, 1, 0, -11, -1, 0, 0, 32, 0, 0, 0, 1]),
        new("/Items/2", [1, 0, 0, 12.5, 0, 1, 0, -21.75, 0, 0, 1, 4.25, 0, 0, 0, 1]),
        new("/Items/0/Items/0", [1, 0, 0, 11, 0, 1, 0, 32, 0, 0, 1, 53, 0, 0, 0, 1]),
        new("/Items/1/Items/0/Items/0", [0, 1, 0, -9, -1, 0, 0, 100, 0, 0, 1, -18, 0, 0, 0, 1]),
        new("/Items/0/Items/1", [0, -1, 0, 140, 1, 0, 0, -49, 0, 0, 1, 545, 0, 0, 0, 1])
    ];

    private static readonly double[][][] LocalTranslations =
    [
        [
            [-130, 46, -516],
            [46, -53, -22],
            [15, -9, 20],
            [55.125, -93.25, -72.25],
            [26, 15, -93],
            [47.5, -106.75, -70.75],
            [46.25, -66.25, -76.5],
            [-118, 29, -493]
        ],
        [
            [-130, 66, -471],
            [46, -58, -12],
            [15, 11, 65],
            [55.125, -98.25, -62.25],
            [26, 10, -83],
            [47.5, -111.75, -60.75],
            [46.25, -71.25, -66.5],
            [-118, 49, -448]
        ]
    ];

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    private static JsonElement Poses(IEnumerable<Placement> rows, string frame = "assembly-zero", string units = "mm") =>
        JsonSerializer.SerializeToElement(new
        {
            frame, units, placements = rows.Select(p => new { nodeId = p.NodeId, matrixRowMajor = p.MatrixRowMajor })
        });

    private static void Reject(string code, JsonElement points, JsonElement poses,
        Dictionary<string, double[]>? local = null, string units = "mm") =>
        Assert.Equal(code, Assert.Throws<McpException>(() =>
            LocalizeAssembly(units, Bound, points, poses, local)).Message);

    [Theory]
    [InlineData(0, -160, 125, -450)]
    [InlineData(1, -160, 150, -415)]
    public void LocalizesAllImagesIncludingEmptyAxisInManifestOrder(int pair, double x, double y, double z)
    {
        var points = Json(Points[pair]);
        var plan = LocalizeAssembly("mm", Bound, points, Poses(Source));
        Assert.Equal(new[] { x, y, z }, plan.AxisY);
        Assert.Equal(Bound.Select(a => a.NodeId), plan.Placements.Select(p => p.NodeId));
        var input = Source.ToDictionary(p => p.NodeId, p => p.MatrixRowMajor);
        var expected = new Dictionary<string, double[]>();
        for (int i = 0; i < Bound.Length; i++)
        {
            var id = Bound[i].NodeId;
            double[] m = [.. input[id]];
            var offset = LocalTranslations[pair][i];
            (m[3], m[7], m[11]) = (offset[0], offset[1], offset[2]);
            Assert.Equal(m, plan.Placements[i].MatrixRowMajor);
            expected.Add(id, m);
        }
        var checkedPlan = LocalizeAssembly("mm", Bound, points, Poses(Source.Reverse()), expected);
        foreach (var p in checkedPlan.Placements)
        {
            Assert.NotSame(expected[p.NodeId], p.MatrixRowMajor);
            Assert.Equal(expected[p.NodeId], p.MatrixRowMajor);
        }
        var head = expected["/Items/0/Items/1"];
        double[] vertex = [2, 3, 5];
        var world = Enumerable.Range(0, 3).Select(r =>
            head[4*r+3] + vertex.Select((v, k) => head[4*r+k] * v).Sum()).ToArray();
        Assert.Equal(pair == 0 ? new double[] { 12, -7, 25 } : [12, 13, 70], world);
    }

    [Fact]
    public void ReadbackChecksAxisAndBothHolderChainsSeparately()
    {
        const string xml = """
            <Machine><Schema>
              <SCType ID="AxisY">
                <Matrix>
                  <SCType Type="TTranslateX" DefaultValue="-160.123456789"/>
                  <SCType Type="TTranslateY" DefaultValue="125.125"/>
                  <SCType Type="TTranslateZ" DefaultValue="-449.11111111112"/>
                </Matrix>
                <SCType ID="AxisX">
                  <SCType ID="WorkpieceWorkpieceWrapper"><SCType ID="Workpiece"/></SCType>
                </SCType>
              </SCType>
              <SCType ID="AxisZ"><SCType ID="Tool"/></SCType>
            </Schema></Machine>
            """;
        void Check(string input)
        {
            var doc = new XmlDocument { XmlResolver = null };
            doc.LoadXml(input);
            MillingWorker.CheckReferenceXml(doc.DocumentElement!, [-160.123456789, 125.125, -449.11111111112]);
        }
        Check(xml);
        foreach (var bad in new[] { xml.Replace("125.125", "125.13"), xml.Replace("125.125", "NaN"),
            xml.Replace("TTranslateX", "TRotateX"), xml.Replace("WorkpieceWorkpieceWrapper", "Other"),
            xml.Replace("<Matrix>", "<Matrix/><Matrix>") })
            Assert.Equal("REFERENCE_READBACK_FAILED", Assert.Throws<InvalidDataException>(() => Check(bad)).Message);
        foreach (var key in new[] { "AxisZ", "AxisX", "WorkpieceWorkpieceWrapper", "Workpiece", "Tool" })
        {
            var doc = new XmlDocument { XmlResolver = null };
            doc.LoadXml(xml);
            var node = doc.SelectSingleNode($"//SCType[@ID='{key}']")!;
            node.AppendChild(doc.SelectSingleNode("//Matrix")!.CloneNode(true));
            Assert.Throws<InvalidDataException>(() => Check(doc.OuterXml));
        }
    }

    [Fact]
    public async Task PublicToolsAgreeBeforeGeometryInspection()
    {
        var folder = Directory.CreateTempSubdirectory("mm-reference-");
        try
        {
            string path = Path.Combine(folder.FullName, "test.mm.json");
            await File.WriteAllTextAsync(path, """
                {"schema":"mm.assembly/1","units":"mm","nodes":[
                 {"id":"","parent":null,"name":"part","model":"part.osd"}],
                 "models":[{"path":"part.osd","sha256":null,"ch":"not_requested"}],"diagnostics":[]}
                """);
            var layout = Json("""
                {"nodes":[{"id":"Base","parent":null},{"id":"Z","parent":"Base"},
                          {"id":"Y","parent":"Base"},{"id":"X","parent":"Y"}],
                 "bindings":[{"nodeId":"","target":"Z"}]}
                """);
            var assembly = Poses([new("", [0,-1,0,140, 1,0,0,-49, 0,0,1,545, 0,0,0,1])]);
            var points = Json(Points[0]);
            var result = Json(await LocalizeAssemblyPoses(path, layout, points, assembly, default));
            var poses = result.GetProperty("poses");
            var matrix = poses.GetProperty("placements")[0].GetProperty("matrixRowMajor").Deserialize<double[]>();
            Assert.Equal(new double[] { 0,-1,0,15, 1,0,0,-9, 0,0,1,20, 0,0,0,1 }, matrix);
            var report = Json(await CheckMillingExport(path, layout, poses, default,
                referencePoints: points, assemblyPoses: assembly));
            Assert.True(JsonElement.DeepEquals(result.GetProperty("reference"), report.GetProperty("reference")));
            Assert.False(report.GetProperty("inputsAccepted").GetBoolean());
            Assert.Equal("MODEL_UNAVAILABLE", Assert.Single(report.GetProperty("blockers").EnumerateArray()).GetString());
            var other = Json(Points[1]);
            Assert.Equal("REFERENCE_CONFLICT", (await Assert.ThrowsAsync<McpException>(() =>
                CheckMillingExport(path, layout, poses, default, referencePoints: other, assemblyPoses: assembly))).Message);
            Assert.Equal("REFERENCE_PAIR_REQUIRED", (await Assert.ThrowsAsync<McpException>(() =>
                CheckMillingExport(path, layout, poses, default, referencePoints: points))).Message);
            Assert.Single(folder.GetFiles());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void RetainsDoublePrecisionAndAllowsCoincidentReferencePoints()
    {
        var points = Json("""
            {"frame":"assembly-zero","units":"mm","spindleFace":[1000000000,1.1,2.2],
             "tableCenter":[1000000000,1.1,2.2]}
            """);
        Assignment[] bound = [new("", "part.osd", "Z")];
        Placement[] source = [new("", [1,0,0,1000000000.125, 0,1,0,1.3, 0,0,1,3.3, 0,0,0,1])];
        var plan = LocalizeAssembly("mm", bound, points, Poses(source));
        Assert.Equal(new double[] { 0, 0, 0 }, plan.AxisY);
        var m = Assert.Single(plan.Placements).MatrixRowMajor;
        Assert.Equal(0.125, m[3]);
        Assert.Equal(1.3 - 1.1, m[7]);
        Assert.Equal(3.3 - 2.2, m[11]);
    }

    [Fact]
    public void RejectsLegacyZDoubleTranslationAndAnySingleChangedOccurrence()
    {
        var points = Json(Points[0]);
        var poses = Poses(Source);
        var plan = LocalizeAssembly("mm", Bound, points, poses);
        var wrong = plan.Placements.ToDictionary(p => p.NodeId, p => p.MatrixRowMajor);
        foreach (var matrix in wrong.Values)
        {
            double before = matrix[3];
            matrix[3] = Math.BitIncrement(before);
            Reject("REFERENCE_CONFLICT", points, poses, wrong);
            matrix[3] = before;
        }
        var twice = LocalizeAssembly("mm", Bound, points, Poses(plan.Placements));
        Reject("REFERENCE_CONFLICT", points, poses, twice.Placements.ToDictionary(p => p.NodeId, p => p.MatrixRowMajor));
        var z = wrong["/Items/0/Items/1"];
        z[11] -= 400;
        Reject("REFERENCE_CONFLICT", points, poses, wrong);
        z[11] += 400;
        (z[0], z[1], z[4], z[5]) = (1, 0, 0, 1);
        Reject("REFERENCE_CONFLICT", points, poses, wrong);
        wrong.Remove("");
        Reject("REFERENCE_CONFLICT", points, poses, wrong);
    }

    [Fact]
    public void RejectsInvalidReferencePoints()
    {
        string p = Points[0];
        var poses = Poses(Source);
        foreach (string bad in new[]
        {
            "null", "[]", "{}", p.Replace("assembly-zero", "Base"), p.Replace("mm", "in"),
            p.Replace("spindleFace", "SpindleFace"), p.Replace("tableCenter", "extra"),
            p.Replace("[125,-40,525]", "null"), p.Replace("[125,-40,525]", "[1,2]"),
            p.Replace("125,", "false,"), p.Replace("525]", "525,1]"), p.Replace("525]", "1e309]"),
            p.Replace("-35,", "\"-35\","), p.Replace("125,", "1e308,").Replace("-35,", "-1e308,"),
            p.Replace("{", "{\"extra\":0,"), p.Replace("{", "{\"units\":\"mm\",")
        })
            Reject("REFERENCE_FORMAT", Json(bad), poses);
        Reject("REFERENCE_FORMAT", default, poses);
    }

    [Fact]
    public void RejectsIllDefinedAssemblyPoses()
    {
        var points = Json(Points[0]);
        var poses = Poses(Source);
        Reject("POSE_FRAME", points, Poses(Source, "Base"));
        Reject("POSE_UNITS", points, Poses(Source, units: "in"));
        Reject("POSE_UNITS", points, poses, units: "unknown");
        Reject("POSE_FORMAT", points, default);
        Reject("POSE_FORMAT", points, Json("null"));
        Reject("POSE_FORMAT", points, Json(poses.GetRawText().Replace("\"units\"", "\"units\":\"mm\",\"units\"")));
        Reject("POSE_DUPLICATE", points, Poses(Source.Append(Source[0])));
        Reject("POSE_SOURCE", points, Poses(Source.Append(Source[0] with { NodeId = "/Items/0" })));
        Reject("POSE_INCOMPLETE", points, Poses(Source.Skip(1)));
        var bad = JsonNode.Parse(poses.GetRawText())!;
        bad["placements"]![0]!["matrixRowMajor"]![0] = -1;
        Reject("POSE_MATRIX", points, bad.Deserialize<JsonElement>());
        bad["placements"]![0]!["matrixRowMajor"]![0] = 1;
        bad["placements"]![0]!["matrixRowMajor"]![3] = 1e308;
        Reject("REFERENCE_FORMAT", Json(Points[0].Replace("-35,", "-1e308,")), bad.Deserialize<JsonElement>());
    }
}
