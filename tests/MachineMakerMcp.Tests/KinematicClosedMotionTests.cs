using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicClosedMotionTests
{
    [Fact]
    public void ExportsNonlinearClosedTimelineWithTwoInputCommands()
    {
        var definition = JsonSerializer.Deserialize<JsonElement>("""
            {"name":"Closed fixture","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"First","parent":"Base","kind":"linear","address":"X1","direction":[1,0,0],"min":0,"max":2},
              {"id":"Second","parent":"First","kind":"linear","address":"X2","direction":[1,0,0],"min":0,"max":2},
              {"id":"Cam","parent":"Second","kind":"linear","direction":[1,0,0],"min":0,"max":2,
               "drive":{"source":"Second","law":{"type":"polynomial","coefficients":[0,0,0.25]}}},
              {"id":"Slider","parent":"Cam","kind":"linear","address":"Y","direction":[0,1,0],"min":0,"max":5,"home":5}
            ]}
            """);
        var keyframes = JsonSerializer.Deserialize<JsonElement>("""
            [{"time":2,"positions":{"X1":0,"X2":0}},
             {"time":6,"positions":{"X1":0.5,"X2":0.25}}]
            """);
        var closedMotion = new ArchiveClosureSetup([new("Slider", "Base", [0, 0, 0], DistanceMm: 5)],
            ["Y"], PositionToleranceMm: 0.06);
        var response = OsdTools.ExportKinematicMotionXml(definition, keyframes, 0.02, 0.02, closedMotion);
        var result = JsonSerializer.Deserialize<JsonElement>(response);
        Assert.True(result.GetProperty("status").GetString() == "sampled_within_tolerances", response);
        Assert.Equal(2, result.GetProperty("startTime").GetDouble());
        Assert.Equal(6, result.GetProperty("endTime").GetDouble());
        Assert.Equal(33, result.GetProperty("verificationSamples").GetInt32());
        Assert.InRange(result.GetProperty("maxLocalShiftErrorMm").GetDouble(), 0, 0.02);
        Assert.InRange(result.GetProperty("closures")[0].GetProperty("maxPositionErrorMm").GetDouble(), 0, 0.06);

        var xml = XDocument.Parse(result.GetProperty("xml").GetString()!);
        var state = Assert.Single(xml.Descendants("MachineStateParameters").Single().Elements());
        Assert.Equal("Path", (string?)state.Element("Address")?.Attribute("DefaultValue"));
        Assert.Equal(1d, (double?)state.Element("Max")?.Attribute("DefaultValue"));
        var parameters = xml.Descendants("ParameterName").ToArray();
        Assert.True(parameters.Length > 3);
        Assert.All(parameters, parameter => Assert.Equal("ClosedPathAxisPos", (string?)parameter.Attribute("DefaultValue")));

        var invalid = closedMotion with { Closures = [new("Slider", "Base", [0, 0, 0], DistanceMm: 9)] };
        Assert.Contains("KINEMATIC_MOTION_XML_SOLVE", Assert.Throws<McpException>(() =>
            OsdTools.ExportKinematicMotionXml(definition, keyframes, 0.02, 0.02, invalid)).Message);
    }

    [Fact]
    public void ContinuesMultipleLeadingCommandsAndReportsOnlyConvergedPoses()
    {
        var definition = JsonSerializer.SerializeToElement(new
        {
            name = "Closed fixture",
            nodes = new object[]
            {
                new { id = "Base", kind = "base" },
                Axis("PlatformX", "Base", [1, 0, 0]),
                Axis("PlatformY", "PlatformX", [0, 1, 0]),
                Axis("BranchX", "Base", [1, 0, 0], maximum: 7),
                Axis("BranchY", "BranchX", [0, 1, 0]),
                Axis("Roller", "Base", [1, 0, 0])
            }
        });
        KinematicClosure[] closures =
        [
            new("BranchY", "PlatformY", [0, 0, 0]),
            new("Roller", "PlatformX", [0, 0, 0], DistanceMm: 2)
        ];
        var keyframes = JsonSerializer.SerializeToElement(new[]
        {
            new { time = 0, positions = new { PlatformX = 0, PlatformY = -2 } },
            new { time = 1, positions = new { PlatformX = 4, PlatformY = 4 } },
            new { time = 2, positions = new { PlatformX = 10, PlatformY = 2 } }
        });
        var result = JsonSerializer.Deserialize<JsonElement>(OsdTools.SolveClosedMotion(definition, closures,
            ["BranchX", "BranchY", "Roller"], keyframes, [0.5, 1.25, 2],
            JsonSerializer.SerializeToElement(new { Roller = -2 })));
        Assert.Equal("not_converged", result.GetProperty("status").GetString());
        var frames = result.GetProperty("frames");
        Assert.Equal(2, frames.GetArrayLength());
        CheckFrame(frames[0], 0.5, 2, 1);
        CheckFrame(frames[1], 1.25, 5.5, 3.5);
        var failure = result.GetProperty("failure");
        Assert.Equal(2, failure.GetProperty("time").GetDouble());
        Assert.Equal(1.25, failure.GetProperty("lastConvergedTime").GetDouble());
        Assert.True(failure.GetProperty("positionErrorMm").GetDouble() > 0.001);
    }

    private static void CheckFrame(JsonElement frame, double time, double x, double y)
    {
        Assert.Equal(time, frame.GetProperty("time").GetDouble());
        var positions = frame.GetProperty("positions");
        Assert.Equal(x, positions.GetProperty("PlatformX").GetDouble(), 9);
        Assert.Equal(y, positions.GetProperty("PlatformY").GetDouble(), 9);
        Assert.InRange(Math.Abs(positions.GetProperty("Roller").GetDouble() - (x - 2)), 0, 0.001);
        var node = frame.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == "BranchY");
        var world = node.GetProperty("worldMatrix");
        Assert.InRange(Math.Abs(world[3].GetDouble() - x), 0, 0.001);
        Assert.InRange(Math.Abs(world[7].GetDouble() - y), 0, 0.001);
    }

    private static object Axis(string id, string parent, int[] direction, int maximum = 20) =>
        new { id, parent, kind = "linear", address = id, direction, min = -20, max = maximum };
}
