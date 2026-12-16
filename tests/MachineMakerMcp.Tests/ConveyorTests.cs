using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class ConveyorTests
{
    [Fact]
    public void WorkerInputPreservesSectionGeometryAndRejectsUnsupportedVersions()
    {
        using var input = typeof(ConveyorTests).Assembly.GetManifestResourceStream("kinematics.conveyor.json")!;
        using var document = JsonDocument.Parse(input);
        var job = new ConveyorWorker.Job("Sectional conveyor", document.RootElement);
        ConveyorWorker.Validate(job);
        var transported = JsonSerializer.Deserialize<ConveyorWorker.Job>(JsonSerializer.Serialize(job))!;
        Assert.True(JsonElement.DeepEquals(job.Definition, transported.Definition));
        Assert.Equal(75, transported.Definition.GetProperty("sections")[1].GetProperty("rollerPitch").GetInt32());

        using var unsupported = JsonDocument.Parse("""{"version":2,"sections":[{}]}""");
        Assert.Equal(ConveyorWorker.InputError, Assert.Throws<InvalidDataException>(() =>
            ConveyorWorker.Validate(job with { Definition = unsupported.RootElement })).Message);
    }

    [Fact]
    public async Task BuildsStaticCurveInclineAndRollersAndRecoversTheAuthoredRoute()
    {
        var source = JsonNode.Parse("""
            {"version":1,"sections":[
              {"id":"curve","inletId":"in1","outletId":"out1","kind":"curvedBelt",
               "start":{"position":[0,0,800],"rotation":[0,0,0,1]},"radius":1000,"sweepDegrees":90},
              {"id":"ramp","inletId":"in2","outletId":"out2","kind":"inclinedBelt",
               "start":{"position":[-1000,1000,800],"rotation":[0,0,0.7071067811865475,0.7071067811865476]},
               "length":900,"rise":200,"transitionLength":100},
              {"id":"rollers","inletId":"in3","outletId":"out3","kind":"roller",
               "start":{"position":[0,0,1000],"rotation":[0,0,0.7071067811865475,0.7071067811865476]},
               "length":600,"rollerDiameter":50,"rollerPitch":75}],
             "connections":[{"id":"turn","fromSectionId":"curve","fromPortId":"out1","toSectionId":"ramp","toPortId":"in2"}],
             "drives":[{"id":"drive1","workingSpeed":200,"speedLimit":200,"acceleration":500,"deceleration":500}]}
            """)!;
        const string caption = "Conveyor fixture";
        var sections = ConveyorRoute.Read(new(caption, source.Deserialize<JsonElement>()));
        Assert.Equal(Math.PI * 500, sections[0].PathLength, 8);
        var ramp = sections[1];
        Assert.Equal(0, ramp.At(0).Pitch, 10);
        Assert.Equal(100, ramp.At(450).Center.Z, 8);
        Assert.Equal(200, ramp.At(900).Center.Z, 8);
        Assert.Equal(0, ramp.At(900).Pitch, 10);
        Assert.Equal(1000, ramp.Outlet.Position.Z, 8);
        Assert.InRange(ramp.Outlet.Position.X, -1900, -1800);

        source["sections"]![2]!["start"]!["position"] = JsonSerializer.SerializeToNode(ramp.Outlet.Position.Coordinates);
        source["connections"]!.AsArray().Add(JsonNode.Parse("""
            {"id":"join","fromSectionId":"ramp","fromPortId":"out2","toSectionId":"rollers","toPortId":"in3"}
            """));
        var definition = source.Deserialize<JsonElement>();
        using var created = JsonDocument.Parse(await ConveyorTools.CreateSectionalConveyor(caption, definition, default));
        var result = created.RootElement;
        string directory = result.GetProperty("directory").GetString()!;
        string xml = result.GetProperty("xml").GetString()!;
        try
        {
            Assert.False(result.GetProperty("nativeProfile").GetBoolean());
            Assert.False(result.GetProperty("motionChecked").GetBoolean());
            Assert.Equal(3, result.GetProperty("sectionCount").GetInt32());
            Assert.Equal("definitionOnly", result.GetProperty("readBackScope").GetString());
            Assert.Equal(3, XDocument.Load(xml).Descendants("ImageFile").Count());
            foreach (var section in result.GetProperty("sections").EnumerateArray())
            {
                string path = Path.Combine(directory, section.GetProperty("model").GetString()!);
                var osd = File.ReadAllBytes(path);
                Assert.Equal(section.GetProperty("sha256").GetString(), OsdTools.Hash(osd));
                Assert.NotEmpty(OsdMesh.Decode(osd, false, default).Triangles);
            }
            using var inspected = JsonDocument.Parse(await ConveyorTools.InspectSectionalConveyor(xml, default,
                result.GetProperty("xmlSha256").GetString()));
            var edit = inspected.RootElement.GetProperty("creationArguments");
            Assert.Equal(caption, edit.GetProperty("caption").GetString());
            Assert.True(JsonElement.DeepEquals(definition, edit.GetProperty("definition")));
        }
        finally
        {
            foreach (var file in result.GetProperty("images").EnumerateArray())
                File.Delete(Path.Combine(directory, "Images", file.GetString()!));
            Directory.Delete(Path.Combine(directory, "Images"));
            File.Delete(xml);
            Directory.Delete(directory);
        }
    }
}
