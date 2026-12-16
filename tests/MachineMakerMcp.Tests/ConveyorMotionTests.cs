using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class ConveyorMotionTests
{
    [Fact]
    public void FollowsConnectedRouteAndReportsStationSensorAndHeldLoad()
    {
        using var machine = JsonDocument.Parse("""
            {"version":1,"sections":[
              {"id":"Line","inletId":"I1","outletId":"O1","kind":"straightBelt","start":{"position":[0,0,100],"rotation":[0,0,0,1]},"length":100,"width":100},
              {"id":"Bend","inletId":"I2","outletId":"O2","kind":"curvedBelt","start":{"position":[0,100,100],"rotation":[0,0,0,1]},"radius":100,"sweepDegrees":90,"width":100}],
             "connections":[{"id":"Join","fromSectionId":"Line","fromPortId":"O1","toSectionId":"Bend","toPortId":"I2"}],
             "drives":[{"id":"D1","workingSpeed":60,"speedLimit":50},{"id":"D2","workingSpeed":100}],
             "zones":[{"id":"Z1","sectionId":"Line","driveId":"D1","start":0,"end":100},
                      {"id":"Z2","sectionId":"Bend","driveId":"D2","start":0,"end":150,"stopPosition":78.53981633974483,
                       "sensorId":"Beam","releaseEnabled":false}],
             "stations":[{"id":"Check","sectionId":"Line","position":50}],
             "sensors":[{"id":"Beam","sectionId":"Bend"}]}
            """);
        using var scenario = JsonDocument.Parse("""
            {"startSectionId":"Line","times":[0,1.5,3.2,4],"stationDwells":{"Check":1},
             "loads":[{"id":"A","length":20,"width":40},{"id":"B","length":20,"width":110,"startDistance":10}]}
            """);
        using var output = JsonDocument.Parse(ConveyorMotionTools.PreviewConveyorMotion(machine.RootElement, scenario.RootElement));
        var samples = output.RootElement.GetProperty("samples");
        Assert.Equal("mm.conveyor-motion/1", output.RootElement.GetProperty("schema").GetString());
        Assert.Contains(samples[0].GetProperty("diagnostics").EnumerateArray(),
            diagnostic => diagnostic.GetProperty("code").GetString() == "routeFootprintOverlap");
        Assert.Contains(samples[0].GetProperty("diagnostics").EnumerateArray(),
            diagnostic => diagnostic.GetProperty("code").GetString() == "loadWiderThanSection");
        var paused = samples[1].GetProperty("loads")[0];
        Assert.Equal("stationDwell", paused.GetProperty("state").GetString());
        Assert.Equal("Check", paused.GetProperty("stations")[0].GetString());
        var moving = samples[2].GetProperty("loads")[0];
        Assert.Equal("Bend", moving.GetProperty("sectionId").GetString());
        Assert.Equal(20d, moving.GetProperty("sectionDistance").GetDouble(), 8);
        Assert.Equal(100d, moving.GetProperty("speed").GetDouble(), 8);
        var stopped = samples[3].GetProperty("loads")[0];
        Assert.Equal("held", stopped.GetProperty("state").GetString());
        Assert.Equal("Beam", stopped.GetProperty("activeSensors")[0].GetString());
        Assert.Equal(100 * (Math.Cos(Math.PI / 4) - 1), stopped.GetProperty("position")[0].GetDouble(), 8);
        Assert.Equal(100 + 100 * Math.Sin(Math.PI / 4), stopped.GetProperty("position")[1].GetDouble(), 8);
        Assert.Equal(Math.Sin(Math.PI / 8), stopped.GetProperty("rotation")[2].GetDouble(), 8);
    }
}
