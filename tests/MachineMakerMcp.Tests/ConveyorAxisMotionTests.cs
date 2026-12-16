using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class ConveyorAxisMotionTests
{
    [Fact]
    public async Task PersistsAndReplaysABoxAcrossACurveAndAnInclineThroughTheXmlAxes()
    {
        using var machine = JsonDocument.Parse("""
            {"version":1,"sections":[
              {"id":"Curve","inletId":"I1","outletId":"O1","kind":"curvedBelt",
               "start":{"position":[0,0,100],"rotation":[0,0,0,1]},"radius":100,"sweepDegrees":90,"width":100},
              {"id":"Ramp","inletId":"I2","outletId":"O2","kind":"inclinedBelt",
               "start":{"position":[-100,100,100],"rotation":[0,0,0.7071067811865475,0.7071067811865476]},
               "length":100,"width":100,"rise":20,"transitionLength":20}],
             "connections":[{"id":"Join","fromSectionId":"Curve","fromPortId":"O1","toSectionId":"Ramp","toPortId":"I2"}]}
            """);
        var scenario = JsonSerializer.SerializeToElement(new
        {
            startSectionId = "Curve", times = new[] { 0, Math.PI / 4, Math.PI / 2 + 0.5 }, fallbackSpeed = 100,
            loads = new[] { new { id = "Box", length = 20, width = 30, height = 40 } }
        });
        using var created = JsonDocument.Parse(await ConveyorTools.CreateSectionalConveyor(
            "Conveyor motion fixture", machine.RootElement, default, scenario));
        var result = created.RootElement;
        string directory = result.GetProperty("directory").GetString()!;
        string path = result.GetProperty("xml").GetString()!;
        string sha256 = result.GetProperty("xmlSha256").GetString()!;
        try
        {
            Assert.Equal("dynamicAssembly", result.GetProperty("scope").GetString());
            Assert.Equal("definitionAndScenario", result.GetProperty("readBackScope").GetString());
            Assert.Equal(5, XDocument.Load(path).Descendants("AxisType").Count());

            var motion = result.GetProperty("motion");
            var box = motion.GetProperty("loads")[0];
            var mesh = OsdMesh.Decode(File.ReadAllBytes(Path.Combine(directory, box.GetProperty("model").GetString()!)),
                false, default);
            Assert.Equal(12, mesh.Triangles.Length);
            using var inspected = JsonDocument.Parse(await ConveyorTools.InspectSectionalConveyor(path, default, sha256));
            Assert.True(JsonElement.DeepEquals(scenario, inspected.RootElement.GetProperty("creationArguments").GetProperty("scenario")));
            Assert.True(JsonElement.DeepEquals(motion, inspected.RootElement.GetProperty("motion")));

            var draft = JsonSerializer.SerializeToElement(new { template = new { path, sha256 } });
            var nodeId = box.GetProperty("nodeId").GetString();
            var samples = motion.GetProperty("samples");
            using var bend = JsonDocument.Parse(await OsdTools.PreviewKinematicTemplate(
                draft, samples[1].GetProperty("axisPositions")));
            var bendPose = BoxPose(bend, nodeId);
            double radiusProjection = 100 * Math.Sqrt(0.5);
            Assert.Equal(radiusProjection - 100, bendPose[3].GetDouble(), 8);
            Assert.Equal(radiusProjection, bendPose[7].GetDouble(), 8);
            Assert.Equal(-Math.Sqrt(0.5), bendPose[1].GetDouble(), 8);
            Assert.Equal(Math.Sqrt(0.5), bendPose[5].GetDouble(), 8);

            using var climb = JsonDocument.Parse(await OsdTools.PreviewKinematicTemplate(
                draft, samples[2].GetProperty("axisPositions")));
            var climbPose = BoxPose(climb, nodeId);
            Assert.Equal(100d, climbPose[7].GetDouble(), 8);
            Assert.Equal(110d, climbPose[11].GetDouble(), 8);
            Assert.True(climbPose[1].GetDouble() < -0.9 && climbPose[9].GetDouble() > 0.2);
        }
        finally
        {
            Clean(result);
        }
    }

    [Fact]
    public async Task OneXmlPathParameterKeepsTheLoadOnTheCurveBetweenRequestedTimes()
    {
        using var machine = JsonDocument.Parse("""
            {"version":1,"sections":[
              {"id":"Curve","inletId":"I1","outletId":"O1","kind":"curvedBelt",
               "start":{"position":[50,100,200],"rotation":[0,0,0,1]},"radius":100,"sweepDegrees":-90,"width":100}]}
            """);
        using var scenario = JsonDocument.Parse("""
            {"axisMode":"routeAxis","startSectionId":"Curve","times":[0,2],"fallbackSpeed":100,
             "loads":[{"id":"Box","length":20,"width":30,"startDistance":10}]}
            """);
        using var created = JsonDocument.Parse(await ConveyorTools.CreateSectionalConveyor(
            "Path axis fixture", machine.RootElement, default, scenario.RootElement));
        var result = created.RootElement;
        try
        {
            string path = result.GetProperty("xml").GetString()!;
            var motion = result.GetProperty("motion");
            Assert.Equal(90d, motion.GetProperty("pathAxis").GetProperty("max").GetDouble(), 9);
            Assert.Equal(90d, motion.GetProperty("samples")[1].GetProperty("axisPositions").GetProperty("Path").GetDouble(), 9);
            var parameters = XDocument.Load(path).Descendants("ParameterName").ToArray();
            Assert.Equal(2, parameters.Length);
            Assert.Single(parameters.Select(parameter => parameter.Attribute("DefaultValue")!.Value).Distinct());

            var draft = JsonSerializer.SerializeToElement(new { template = new { path, sha256 = result.GetProperty("xmlSha256") } });
            using var pose = JsonDocument.Parse(await OsdTools.PreviewKinematicTemplate(
                draft, JsonSerializer.SerializeToElement(new { Path = 45 })));
            var frame = BoxPose(pose, motion.GetProperty("loads")[0].GetProperty("nodeId").GetString());
            double radiusProjection = 100 * Math.Sqrt(0.5);
            Assert.Equal(150 - radiusProjection, frame[3].GetDouble(), 8);
            Assert.Equal(100 + radiusProjection, frame[7].GetDouble(), 8);
            Assert.Equal(200, frame[11].GetDouble(), 8);
            Assert.Equal(Math.Sqrt(0.5), frame[1].GetDouble(), 8);
            Assert.Equal(Math.Sqrt(0.5), frame[5].GetDouble(), 8);
        }
        finally
        {
            Clean(result);
        }
    }

    private static void Clean(JsonElement result)
    {
        string directory = result.GetProperty("directory").GetString()!;
        string images = Path.Combine(directory, "Images");
        foreach (var file in result.GetProperty("images").EnumerateArray())
            File.Delete(Path.Combine(images, file.GetString()!));
        Directory.Delete(images);
        File.Delete(result.GetProperty("xml").GetString()!);
        Directory.Delete(directory);
    }

    private static JsonElement BoxPose(JsonDocument preview, string? nodeId) =>
        preview.RootElement.GetProperty("nodes").EnumerateArray()
            .Single(node => node.GetProperty("id").GetString() == nodeId).GetProperty("worldMatrix");
}
