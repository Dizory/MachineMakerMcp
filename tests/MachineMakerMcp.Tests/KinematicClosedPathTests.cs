using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicClosedPathTests
{
    [Fact]
    public async Task ExportsMovingDeltaWithThreeRigidClosingRods()
    {
        var geometry = new KinematicDeltaGeometry(80, 35, 95, 155, [-45, -45, -45], [75, 75, 75],
            [12, -9, 30], [20, 10, -5]);
        string payload = OsdTools.BakeDeltaKinematicPath(geometry, [[20, 23, 18], [24, 21, 22]], "negative",
            positionToleranceMm: 0.18, xmlLinearToleranceMm: 0.025, xmlRotaryToleranceDeg: 0.02);
        var (xml, report) = await Export(payload);
        Assert.Equal(3, report.GetProperty("closures").GetArrayLength());
        Assert.True(Distance(Point(xml, "Platform", 0), Point(xml, "Platform", 1)) > 1);
        foreach (double path in new[] { 0d, 0.173, 0.61, 1 })
            for (int leg = 1; leg <= 3; leg++)
            {
                var elbow = Point(xml, $"RodYaw{leg}", path);
                var rodTip = Point(xml, $"RodTip{leg}", path);
                Assert.Equal(geometry.RodMm, Distance(elbow, rodTip), 8);
                Assert.Equal(geometry.UpperArmMm, Distance(Point(xml, $"BaseAnchor{leg}", path), elbow), 8);
                Assert.InRange(Distance(rodTip, Point(xml, $"PlatformAnchor{leg}", path)), 0, 0.18);
            }
    }

    [Fact]
    public async Task ExportsAClosedFourBarWithAnOpposingRocker()
    {
        var definition = JsonSerializer.SerializeToElement(new
        {
            name = "Lever", nodes = new object[]
            {
                new { id = "Base", kind = "base" },
                Axis("Crank", "Base", "rotary", [0, 0, 1], [0, 0, 0], 35),
                Axis("Coupler", "Crank", "rotary", [0, 0, 1], [20, 0, 0], -25),
                Fixed("CouplerTip", "Coupler", [32, 0, 0]),
                Axis("Rocker", "Base", "rotary", [0, 0, 1], [30, 0, 0], 55),
                Fixed("RockerTip", "Rocker", [24, 0, 0])
            }
        });
        string payload = OsdTools.BakeClosedKinematicPath(definition, [new("CouplerTip", "RockerTip", [0, 0, 0])],
            ["Coupler", "Rocker"], [new() { ["Crank"] = 35 }, new() { ["Crank"] = 53 }],
            positionToleranceMm: 0.07, xmlRotaryToleranceDeg: 0.03);
        var (xml, report) = await Export(payload);
        Assert.Equal(3, report.GetProperty("movingAxes").GetInt32());
        Assert.True(Distance(Point(xml, "RockerTip", 0), Point(xml, "RockerTip", 1)) > 2);
        foreach (double path in new[] { 0d, 0.169, 0.52, 1 })
        {
            Assert.Equal(32, Distance(Point(xml, "Coupler", path), Point(xml, "CouplerTip", path)), 9);
            Assert.InRange(Distance(Point(xml, "CouplerTip", path), Point(xml, "RockerTip", path)), 0, 0.07);
        }
    }

    [Fact]
    public async Task ExportsTwoSimultaneouslyClosingParallelBranches()
    {
        var definition = JsonSerializer.SerializeToElement(new
        {
            name = "Parallel", nodes = new object[]
            {
                new { id = "Base", kind = "base" },
                Axis("Platform", "Base", "linear", [1, 0, 0], [0, 0, 0]),
                Fixed("SocketA", "Platform", [0, 10, 0]), Fixed("SocketB", "Platform", [0, -10, 0]),
                Axis("BranchA", "Base", "linear", [1, 0, 0], [0, 10, 0]),
                Axis("BranchB", "Base", "linear", [-1, 0, 0], [0, -10, 0])
            }
        });
        KinematicClosure[] closures = [new("BranchA", "SocketA", [0, 0, 0], [0, 0, 0]),
            new("BranchB", "SocketB", [0, 0, 0])];
        string payload = OsdTools.BakeClosedKinematicPath(definition, closures, ["BranchA", "BranchB"],
            [new() { ["Platform"] = 1 }, new() { ["Platform"] = 7 }],
            positionToleranceMm: 0.07, xmlLinearToleranceMm: 0.01);
        var (xml, report) = await Export(payload);
        Assert.Equal(2, report.GetProperty("closures").GetArrayLength());
        Assert.True(Distance(Point(xml, "Platform", 0), Point(xml, "Platform", 1)) > 5.9);
        foreach (double path in new[] { 0d, 0.169, 0.52, 1 })
        {
            Assert.InRange(Distance(Point(xml, "BranchA", path), Point(xml, "SocketA", path)), 0, 0.07);
            Assert.InRange(Distance(Point(xml, "BranchB", path), Point(xml, "SocketB", path)), 0, 0.07);
        }
    }

    private static async Task<(XDocument Xml, JsonElement Report)> Export(string payload)
    {
        var report = JsonSerializer.Deserialize<JsonElement>(payload);
        Assert.True(report.GetProperty("status").GetString() == "sampled_within_tolerances", payload);
        string json = await OsdTools.CreateKinematicDraft(report.GetProperty("definition"));
        var draft = JsonSerializer.Deserialize<JsonElement>(json);
        Assert.Equal(1, draft.GetProperty("axes").GetInt32());
        Assert.False(draft.GetProperty("requiresExternalCoordination").GetBoolean());
        var xml = XDocument.Load(draft.GetProperty("path").GetString()!);
        Assert.Equal("Path", (string?)xml.Descendants("MachineStateParameters").Single().Elements().Single()
            .Element("Address")!.Attribute("DefaultValue"));
        return (xml, report);
    }

    private static object Axis(string id, string parent, string kind, int[] direction, int[] origin, double home = 0) =>
        new { id, parent, kind, address = id, direction, origin, home, min = -179, max = 179 };

    private static object Fixed(string id, string parent, int[] origin) => new { id, parent, kind = "fixed", origin };

    private static double Distance(double[] a, double[] b) => a.Zip(b, (x, y) => x - y).Aggregate(0d, double.Hypot);

    private static double[] Point(XDocument xml, string id, double command)
    {
        var node = xml.Descendants("SCType").Single(x => (string?)x.Attribute("ID") == id);
        var identity = new KinematicNode(id, null, "fixed", [0, 0, 0], [0, 0, 1], null, 0, 0, 0, 0, "", 1, 0, null);
        double[] pose = KinematicPoses.Orientation(identity);
        foreach (var joint in node.AncestorsAndSelf("SCType").Reverse())
        {
            double Transform(string type) => (double?)joint.Element("Matrix")?.Elements().SingleOrDefault(
                x => (string?)x.Attribute("Type") == type)?.Attribute("DefaultValue") ?? 0;
            var frame = identity with { Origin = [Transform("TTranslateX"), Transform("TTranslateY"), Transform("TTranslateZ")],
                Rotation = [Transform("TRotateX"), Transform("TRotateY"), Transform("TRotateZ")] };
            pose = KinematicPoses.Multiply(pose, KinematicPoses.JointMatrix(frame, 0, false));
            if ((double?)joint.Element("Scale")?.Attribute("DefaultValue") is not { } scale) continue;
            Assert.Equal("ClosedPathAxisPos", (string?)joint.Element("ParameterName")?.Attribute("DefaultValue"));
            string kind = (string)joint.Element("AxisType")!.Attribute("DefaultValue")!;
            var axis = identity with { Kind = kind == "Rotary" ? "rotary" : "linear" };
            pose = KinematicPoses.Multiply(pose, KinematicPoses.JointMatrix(axis, scale * command, false));
        }
        return [pose[3], pose[7], pose[11]];
    }
}
