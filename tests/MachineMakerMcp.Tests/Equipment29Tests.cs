using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class Equipment29Tests
{
    [Fact]
    public async Task ReplaysIndependentRouteAxesOnOneCurve()
    {
        var definition = Data("""
            {"version":1,"sections":[{"id":"Curve","inletId":"I","outletId":"O","kind":"curvedBelt",
              "start":{"position":[50,100,200],"rotation":[0,0,0,1]},"radius":100,"sweepDegrees":-90,"width":100}]}
            """);
        var scenario = Data("""
            {"axisMode":"routeAxis","startSectionId":"Curve","times":[0,0.5],"fallbackSpeed":100,
             "loads":[{"id":"First","length":20,"width":30,"startDistance":10},
                      {"id":"Second","length":20,"width":30,"startTime":0.25,"startDistance":20}]}
            """);
        var result = Data(await ConveyorTools.CreateSectionalConveyor("Twin path", definition, default, scenario));
        try
        {
            var motion = result.GetProperty("motion");
            Assert.Equal(2, motion.GetProperty("pathAxes").GetArrayLength());
            var axisPositions = motion.GetProperty("samples")[1].GetProperty("axisPositions");
            Assert.Equal(60 * 1.8 / Math.PI, axisPositions.GetProperty("Path").GetDouble(), 9);
            Assert.Equal(45 * 1.8 / Math.PI, axisPositions.GetProperty("Path2").GetDouble(), 9);
            var original = ConveyorMotion.Preview(definition, scenario, default);
            var draft = JsonSerializer.SerializeToElement(new
            {
                template = new { path = result.GetProperty("xml"), sha256 = result.GetProperty("xmlSha256") }
            });
            var pose = Data(await OsdTools.PreviewKinematicTemplate(draft, axisPositions));
            for (int i = 0; i < 2; i++)
            {
                string? node = motion.GetProperty("loads")[i].GetProperty("nodeId").GetString();
                var frame = pose.GetProperty("nodes").EnumerateArray().Single(item => item.GetProperty("id").GetString() == node)
                    .GetProperty("worldMatrix");
                var reference = original.Samples[1].Loads[i].Position;
                Assert.Equal(reference[0], frame[3].GetDouble(), 8);
                Assert.Equal(reference[1], frame[7].GetDouble(), 8);
                Assert.Equal(reference[2], frame[11].GetDouble(), 8);
            }
        }
        finally { Directory.Delete(result.GetProperty("directory").GetString()!, true); }
    }

    [Fact]
    public async Task ReplaysIndependentRouteAxesAcrossCurveAndIncline()
    {
        var definition = Data("""
            {"version":1,"sections":[{"id":"Curve","inletId":"I","outletId":"O","kind":"curvedBelt",
              "start":{"position":[50,100,200],"rotation":[0,0,0,1]},"radius":100,"sweepDegrees":90,"width":100},
             {"id":"Ramp","inletId":"I2","outletId":"O2","kind":"inclinedBelt",
              "start":{"position":[-50,200,200],"rotation":[0,0,0.7071067811865475,0.7071067811865476]},
              "length":100,"width":100,"rise":20,"transitionLength":20}],
              "connections":[{"id":"Join","fromSectionId":"Curve","fromPortId":"O","toSectionId":"Ramp","toPortId":"I2"}]}
            """);
        var scenario = Data("""
            {"axisMode":"routeAxis","startSectionId":"Curve","times":[0,1.8],"fallbackSpeed":100,
             "loads":[{"id":"First","length":20,"width":30,"startDistance":10},
                      {"id":"Second","length":20,"width":30,"startTime":0.75,"startDistance":20}]}
            """);
        var result = Data(await ConveyorTools.CreateSectionalConveyor("Mixed twin path", definition, default, scenario));
        try
        {
            var motion = result.GetProperty("motion");
            Assert.Equal(2, motion.GetProperty("pathAxes").GetArrayLength());
            var axisPositions = motion.GetProperty("samples")[1].GetProperty("axisPositions");
            Assert.Equal("mm", motion.GetProperty("pathAxes")[0].GetProperty("units").GetString());
            Assert.Equal(190, axisPositions.GetProperty("Path").GetDouble(), 9);
            Assert.Equal(125, axisPositions.GetProperty("Path2").GetDouble(), 9);
            var original = ConveyorMotion.Preview(definition, scenario, default);
            var draft = JsonSerializer.SerializeToElement(new
            {
                template = new { path = result.GetProperty("xml"), sha256 = result.GetProperty("xmlSha256") }
            });
            var pose = Data(await OsdTools.PreviewKinematicTemplate(draft, axisPositions));
            for (int i = 0; i < 2; i++)
            {
                string? node = motion.GetProperty("loads")[i].GetProperty("nodeId").GetString();
                var frame = pose.GetProperty("nodes").EnumerateArray().Single(item => item.GetProperty("id").GetString() == node)
                    .GetProperty("worldMatrix");
                var reference = original.Samples[1].Loads[i].Position;
                double error = Math.Sqrt(reference.Select((value, axis) =>
                    Math.Pow(value - frame[axis * 4 + 3].GetDouble(), 2)).Sum());
                Assert.InRange(error, 0, 5);
            }
        }
        finally { Directory.Delete(result.GetProperty("directory").GetString()!, true); }
    }

    [Fact]
    public void PlacesGeneratedFixedTablePlateAndFixtureSurface()
    {
        var definition = Data("""{"name":"Synthetic","nodes":[{"id":"Base","kind":"base"}]}""");
        var setup = Data("""
            {"id":"Stand","parent":"Base","mechanism":"FixedTable","origin":[0,0,13],"surface":{"origin":[0,0,2]},
             "holder":{"id":"Fixture","number":1},
             "geometry":{"plateWidth":200,"plateDepth":150,"plateThickness":20,
                         "pedestalWidth":100,"pedestalDepth":80,"pedestalHeight":100}}
            """);
        var output = Data(OsdTools.GenerateStaticEquipment(definition, setup)).GetProperty("definition");
        var body = output.GetProperty("nodes").EnumerateArray().Single(node => node.GetProperty("id").GetString() == "Stand");
        string path = body.GetProperty("image").GetProperty("path").GetString()!;
        try
        {
            Assert.True(File.Exists(path));
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "Plate.osd")));
            var tree = KinematicTree.ForPreview(output);
            var holder = KinematicPoses.Solve(tree, null).Single(pose => pose.Node.Id == "Fixture");
            Assert.Equal(135, holder.World[11], 8);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public async Task ComputesBothWireIntersectionsInTheMovingFixtureFrame()
    {
        var geometry = Data(await OsdTools.GenerateWireEdmGeometry("Wire",
            Data("""{"lowerZ":0,"upperZ":100,"workpieceZ":20,"workpieceThickness":30}"""),
            positions: Data("""{"X":5,"Y":3,"U":20,"V":10}""")));
        try
        {
            var section = geometry.GetProperty("wire").GetProperty("workpieceSection");
            Assert.Equal(-1, section.GetProperty("lowerInWorkpiece")[0].GetDouble(), 8);
            Assert.Equal(5, section.GetProperty("upperInWorkpiece")[0].GetDouble(), 8);
            Assert.Equal(Math.Sqrt(45), section.GetProperty("offsetMm").GetDouble(), 8);
        }
        finally { Directory.Delete(geometry.GetProperty("folder").GetString()!, true); }
    }

    [Fact]
    public void ChecksFastenerPassageAfterAssemblingAClockedMount()
    {
        var modules = Data("""
            [{"namespace":"Host","definition":{"name":"Host","nodes":[{"id":"Base","kind":"base"}]},
              "addresses":{},"connectors":[{"id":"Seat","node":"Base","role":"out","kind":"fixture"}]},
             {"namespace":"Module","definition":{"name":"Module","nodes":[{"id":"Base","kind":"base"}]},
              "addresses":{},"connectors":[{"id":"Foot","node":"Base","role":"in","kind":"fixture"}],
              "connection":{"host":"Host:Seat","mount":"Foot"},"rotation":[0,0,90]}]
            """);
        const string constraint = """
            [{"host":"Host:Seat","module":"Module","hostHoles":[[0,10.25,8]],"moduleHoles":[[10,0,8]],
              "fitToleranceMm":0.3,"seatToleranceMm":0.001,"angleToleranceDeg":0.01,
              "payloadKg":12,"maxPayloadKg":15,"fastenerDiameterMm":7.5}]
            """;
        var result = Data(OsdTools.AssembleCheckedEquipmentCell("Fit", "Milling", modules, Data(constraint)));
        Assert.Equal(0.25, result.GetProperty("mountingChecks")[0].GetProperty("minFastenerMarginMm").GetDouble(), 8);
        Assert.Throws<McpException>(() => OsdTools.AssembleCheckedEquipmentCell("Fit", "Milling", modules,
            Data(constraint.Replace("7.5", "7.9"))));
    }

    private static JsonElement Data(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
