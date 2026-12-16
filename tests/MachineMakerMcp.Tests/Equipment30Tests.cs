using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class Equipment30Tests
{
    [Fact]
    public void AcceleratesBrakesQueuesAndFeedsAPacedReceiver()
    {
        var definition = Data("""
            {"version":1,"sections":[{"id":"Belt","inletId":"I","outletId":"O","kind":"straightBelt","length":100,
              "start":{"position":[0,0,100],"rotation":[0,0,0,1]},"width":100}]}
            """);
        var scenario = Data("""
            {"startSectionId":"Belt","times":[0,0.5,1,1.8,2.25,3,4,5,7],"fallbackSpeed":50,
             "dynamics":{"acceleration":100,"deceleration":100,"gap":10,"sources":[{"id":"Feeder"}],
               "receiver":{"id":"Outlet","availableAt":4,"serviceTime":1,"capacity":1}},
             "loads":[{"id":"First","sourceId":"Feeder","length":20,"width":30},
               {"id":"Second","sourceId":"Feeder","length":20,"width":30},
               {"id":"Third","sourceId":"Feeder","length":20,"width":30}]}
            """);
        var preview = ConveyorMotion.Preview(definition, scenario, default);
        var halfSecond = preview.Samples.Single(sample => sample.Time == 0.5);
        var first = Assert.Single(halfSecond.Loads);
        Assert.Equal(12.5, first.RouteDistance, 6);
        Assert.Equal(50, first.Speed, 6);
        Assert.Equal(2, halfSecond.Diagnostics.Count);
        Assert.Equal("braking", LoadAt(2.25, "First").State);
        Assert.Equal("waitingReceiver", LoadAt(3, "First").State);
        Assert.Equal("finished", LoadAt(4, "First").State);
        Assert.Equal("waitingReceiver", LoadAt(7, "Second").State);
        Assert.Equal("queued", LoadAt(7, "Third").State);
        Assert.Equal(70, LoadAt(7, "Third").RouteDistance, 5);
        foreach (var sample in preview.Samples)
        {
            var occupied = sample.Loads.Where(load => load.State != "finished")
                .OrderBy(load => load.RouteDistance).ToArray();
            Assert.All(occupied.Zip(occupied.Skip(1)), pair =>
                Assert.True(pair.Second.RouteDistance - pair.First.RouteDistance >= 30 - 1e-8));
        }

        ConveyorMotion.LoadPosition LoadAt(double time, string id) =>
            preview.Samples.Single(sample => sample.Time == time).Loads.Single(load => load.LoadId == id);
    }

    [Fact]
    public void FeedsAnUnoccupiedDownstreamSourceWhileProtectingTheFollowingLoadsBrakingGap()
    {
        var definition = Data("""
            {"version":1,"sections":[{"id":"Belt","inletId":"I","outletId":"O","kind":"straightBelt","length":300,
              "start":{"position":[0,0,100],"rotation":[0,0,0,1]},"width":100}]}
            """);
        var scenario = Data("""
            {"startSectionId":"Belt","times":[0.5],"fallbackSpeed":50,
             "dynamics":{"acceleration":100,"deceleration":100,"gap":10,
               "sources":[{"id":"Entry"},{"id":"Near","distance":50},{"id":"Far","distance":100}]},
             "loads":[{"id":"Following","sourceId":"Entry","length":20,"width":30},
               {"id":"TooClose","sourceId":"Near","startTime":0.5,"length":20,"width":30},
               {"id":"Clear","sourceId":"Far","startTime":0.5,"length":20,"width":30}]}
            """);

        var sample = Assert.Single(ConveyorMotion.Preview(definition, scenario, default).Samples);
        Assert.Equal(12.5, sample.Loads.Single(load => load.LoadId == "Following").RouteDistance, 6);
        Assert.Equal(100d, sample.Loads.Single(load => load.LoadId == "Clear").RouteDistance, 6);
        Assert.DoesNotContain(sample.Loads, load => load.LoadId == "TooClose");
        Assert.Single(sample.Diagnostics);
    }

    [Fact]
    public void TransfersFromASourceThroughAGripperAndAMovingCarrierAndBack()
    {
        var definition = Data("""
            {"name":"Transfer cell","nodes":[{"id":"Base","kind":"base"},
              {"id":"BeltMount","kind":"fixed","parent":"Base","origin":[100,50,12],"rotation":[0,0,90]},
              {"id":"FeederFrame","kind":"fixed","parent":"Base","origin":[100,50,72],"rotation":[0,0,90]},
              {"id":"Rail","kind":"linear","parent":"Base","direction":[-1,0,0],"address":"X","min":0,"max":100},
              {"id":"Grip","kind":"tool","parent":"Rail","origin":[100,50,77],"rotation":[0,0,90],"number":1,
               "applications":["Gripper"]},
              {"id":"Part","kind":"workpiece","parent":"Base","number":1}]}
            """);
        var scenario = Data("""
            {"workpiece":"Part","owner":"Feeder","sources":[{"id":"Feeder","node":"FeederFrame","origin":[0,0,5]}],
             "conveyor":{"id":"Pallet","anchor":"BeltMount","loadId":"Carrier","origin":[0,0,5],
               "definition":{"version":1,"sections":[{"id":"Belt","inletId":"I","outletId":"O","kind":"straightBelt",
                 "start":{"position":[0,0,60],"rotation":[0,0,0,1]},"length":100,"width":100}]},
               "motion":{"startSectionId":"Belt","fallbackSpeed":10,"loads":[{"id":"Carrier","startTime":1,"length":20,"width":20}]}},
             "samples":[
               {"time":0,"positions":{"X":0},"closed":["Grip"],"transfer":{"from":"Feeder","to":"Grip"}},
               {"time":0.5,"positions":{"X":0},"closed":["Grip"],"transfer":{"from":"Grip","to":"Pallet"}},
               {"time":1,"positions":{"X":0},"closed":["Grip"],"transfer":{"from":"Grip","to":"Pallet"}},
               {"time":2,"positions":{"X":55},"closed":[]},
               {"time":3,"positions":{"X":20},"closed":["Grip"],"transfer":{"from":"Pallet","to":"Grip"}},
               {"time":4,"positions":{"X":0},"closed":["Grip"],"transfer":{"from":"Grip","to":"Feeder"}},
               {"time":5,"positions":{"X":77},"closed":[]}]}
            """);
        var samples = Data(OsdTools.PreviewWorkpieceHandoff(definition, scenario)).GetProperty("samples");
        Assert.Equal("transferred", Status(0));
        Assert.Equal("receiverUnavailable", Status(1));
        Assert.Equal("Grip", Owner(1));
        Assert.Equal("transferred", Status(2));
        Assert.Equal("Pallet", Owner(3));
        Assert.Equal(90, samples[3].GetProperty("worldMatrix")[3].GetDouble(), 9);
        Assert.Equal(50, samples[3].GetProperty("worldMatrix")[7].GetDouble(), 9);
        Assert.Equal(77, samples[3].GetProperty("worldMatrix")[11].GetDouble(), 9);
        Assert.Equal(1, samples[3].GetProperty("worldMatrix")[4].GetDouble(), 9);
        Assert.Equal(10, samples[3].GetProperty("conveyor").GetProperty("routeDistance").GetDouble(), 9);
        Assert.Equal("transferred", Status(4));
        Assert.Equal("Grip", Owner(4));
        Assert.Equal("transferred", Status(5));
        Assert.Equal("Feeder", Owner(6));
        Assert.Equal(100, samples[6].GetProperty("worldMatrix")[3].GetDouble(), 9);

        string? Status(int index) => samples[index].GetProperty("transfer").GetProperty("status").GetString();
        string? Owner(int index) => samples[index].GetProperty("owner").GetString();
    }

    [Fact]
    public void KeepsOwnershipUntilGrippersMeetThenCarriesWorkpieceWithoutAPoseJump()
    {
        var definition = Data("""
            {"name":"Fixture","nodes":[{"id":"Base","kind":"base"},
              {"id":"A","kind":"tool","parent":"Base","applications":["Gripper"],"number":1},
              {"id":"Carriage","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X","min":0,"max":100},
              {"id":"B","kind":"tool","parent":"Carriage","applications":["Gripper"],"number":2},
              {"id":"Part","kind":"workpiece","parent":"Base","number":1,"origin":[0,0,5]}]}
            """);
        var scenario = Data("""
            {"workpiece":"Part","owner":"A","samples":[
              {"time":0,"positions":{"X":10},"closed":["A","B"],"transfer":{"from":"A","to":"B","origin":[0,0,5]}},
              {"time":1,"positions":{"X":0},"closed":["A"],"transfer":{"from":"A","to":"B","origin":[0,0,5]}},
              {"time":2,"positions":{"X":0},"closed":["A","B"],"transfer":{"from":"A","to":"B","origin":[0,0,5]}},
              {"time":3,"positions":{"X":50},"closed":["B"]}]}
            """);
        var samples = Data(OsdTools.PreviewWorkpieceHandoff(definition, scenario)).GetProperty("samples");
        Assert.Equal("poseMismatch", samples[0].GetProperty("transfer").GetProperty("status").GetString());
        Assert.Equal("receiverOpen", samples[1].GetProperty("transfer").GetProperty("status").GetString());
        Assert.Equal("A", samples[1].GetProperty("owner").GetString());
        Assert.Equal("transferred", samples[2].GetProperty("transfer").GetProperty("status").GetString());
        Assert.Equal("B", samples[2].GetProperty("owner").GetString());
        Assert.True(JsonElement.DeepEquals(samples[1].GetProperty("worldMatrix"), samples[2].GetProperty("worldMatrix")));
        Assert.Equal(50, samples[3].GetProperty("worldMatrix")[3].GetDouble(), 9);
        Assert.Equal(5, samples[3].GetProperty("worldMatrix")[11].GetDouble(), 9);
    }

    [Theory]
    [InlineData("rectangular", true)]
    [InlineData("round", false)]
    public void BuildsParametricTableVariants(string shape, bool grooved)
    {
        var definition = Data("""{"name":"Fixture","nodes":[{"id":"Base","kind":"base"}]}""");
        JsonElement setup = Data("""
            {"id":"Stand","parent":"Base","mechanism":"FixedTable","holder":{"id":"Fixture","number":1},
             "geometry":{"plateWidth":200,"plateDepth":200,"plateThickness":20,"pedestalWidth":100,
               "pedestalDepth":80,"pedestalHeight":100,"plateShape":"SHAPE","support":"fourLegs","legWidth":20,"legDepth":20
               SLOT}}
            """.Replace("SHAPE", shape).Replace("SLOT", grooved ?
                ""","tSlots":{"count":2,"pitch":50,"mouthWidth":10,"cavityWidth":20,"lip":3,"depth":8}""" : ""));
        var output = Data(OsdTools.GenerateStaticEquipment(definition, setup)).GetProperty("definition");
        string path = output.GetProperty("nodes").EnumerateArray().Single(node => node.GetProperty("id").GetString() == "Stand")
            .GetProperty("image").GetProperty("path").GetString()!;
        string directory = Path.GetDirectoryName(path)!;
        try
        {
            var legs = OsdMesh.Decode(File.ReadAllBytes(path), false, default);
            Assert.Equal(48, legs.Triangles.Length);
            var plate = OsdMesh.Decode(File.ReadAllBytes(Path.Combine(directory, "Plate.osd")), false, default);
            Assert.Equal(grooved ? 76 : 256, plate.Triangles.Length);
            if (grooved)
            {
                Assert.Contains(plate.Vertices, point => point[0] == 15 && point[2] == 112);
                Assert.Contains(plate.Vertices, point => point[0] == 20 && point[2] == 117);
            }
            else Assert.All(plate.Vertices.Where(point => point[0] != 0 || point[1] != 0), point =>
                Assert.InRange(double.Hypot(point[0], point[1]), 99.999, 100.001));
        }
        finally { Directory.Delete(directory, true); }
    }

    private static JsonElement Data(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
