using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicRotaryTests
{
    [Fact]
    public void RotaryFollowerSharesCertifiedOrientationAcrossXmlAndCollision()
    {
        using var definition = JsonDocument.Parse("""
            {"name":"Compound rotary chain","nodes":[
              {"id":"Base","kind":"base"},
              {"id":"Master","kind":"rotary","parent":"Base","direction":[0,0,1],"address":"B",
               "min":-80,"max":105,"home":-13,"design":17},
              {"id":"Pivot","kind":"rotary","parent":"Base","direction":[3,4,5],"origin":[10,20,30],
               "min":-10,"max":10,"drive":{"source":"Master","xmlTolerance":0.05,
                 "law":{"type":"sine","amplitude":6,"frequency":-0.9,"phaseDeg":31,"offset":2}},
               "image":{"path":"pivot.osd","frame":"machineHome",
                 "sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}},
              {"id":"Slide","kind":"linear","parent":"Pivot","direction":[1,0,0],"origin":[40,0,0],
               "min":-3,"max":3,"drive":{"source":"Pivot","xmlTolerance":0.02,
                 "law":{"type":"polynomial","coefficients":[0.1,0.02,0.001]}}}
            ]}
            """);
        var tree = KinematicTree.Parse(definition.RootElement);
        var reports = new Dictionary<string, KinematicHarmonicApproximation>();
        var expanded = KinematicDriveExport.Expand(tree, reports);
        var rotary = reports["Pivot"];
        var slide = reports["Slide"];
        Assert.NotEmpty(rotary.RotaryJoints);
        Assert.All(rotary.RotaryJoints, joint => Assert.True(joint.Scale > 0));
        Assert.InRange(rotary.MaximumError, 0, 0.05);
        Assert.Equal(-80, rotary.Minimum);
        Assert.Equal(105, rotary.Maximum);
        Assert.NotEmpty(slide.Harmonics);
        var collision = KinematicTree.ForCollision(definition.RootElement, out _, out var normalization,
            out bool approximated);
        Assert.True(approximated);
        Assert.Equal(expanded.Nodes.Select(n => n.Id), collision.Nodes.Select(n => n.Id));
        var xml = KinematicXml.Build(tree, definition.RootElement, "RotaryExample", Guid.Empty);
        var parameter = Assert.Single(xml.Descendants("MachineStateParameters").Single().Elements());
        Assert.Equal("B", (string?)parameter.Element("Address")?.Attribute("DefaultValue"));
        Assert.All(xml.Descendants("ParameterName"),
            p => Assert.Equal("MasterPos", (string?)p.Attribute("DefaultValue")));

        var authoredPivot = tree.Nodes.Single(n => n.Id == "Pivot");
        var master = tree.Nodes.Single(n => n.Id == "Master");
        var expandedPivot = expanded.Nodes.Single(n => n.Id == "Pivot");
        var xmlPivot = xml.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == "Pivot");
        var authoredHome = KinematicPoses.Solve(tree, null).Single(p => p.Node.Id == "Pivot").World;
        var homeLocalToWorld = KinematicPoses.Multiply(authoredHome, normalization["Pivot"]);
        AssertMatrix(KinematicXml.Basis(expandedPivot), homeLocalToWorld);
        Assert.Throws<McpException>(() => KinematicRotary.Fit(authoredPivot, master, 1e-8, 1));

        for (int command = -80; command <= 105; command++)
        {
            using var positions = JsonDocument.Parse(JsonSerializer.Serialize(new { B = command }));
            var authored = KinematicPoses.Solve(tree, positions.RootElement).ToDictionary(p => p.Node.Id);
            var actual = KinematicPoses.Solve(collision, positions.RootElement).ToDictionary(p => p.Node.Id);
            var authoredWorld = authored["Pivot"].World;
            var actualWorld = actual["Pivot"].World;
            AssertMatrix(actualWorld, XmlPose(xmlPivot, expandedPivot, command - master.Design));
            for (int i = 3; i <= 11; i += 4) Assert.Equal(authoredWorld[i], actualWorld[i], 11);
            double frobenius = Math.Sqrt(new[] { 0, 1, 2, 4, 5, 6, 8, 9, 10 }
                .Sum(i => Math.Pow(authoredWorld[i] - actualWorld[i], 2)));
            double error = 2 * Math.Asin(frobenius / (2 * Math.Sqrt(2))) * (180 / Math.PI);
            Assert.InRange(error, 0, rotary.MaximumError + 1e-10);

            var expectedSlide = authored["Slide"].Local;
            var finalSlide = actual["Slide"].World;
            var expectedSlideWorld = KinematicPoses.Multiply(actualWorld, expectedSlide);
            double distance = double.Hypot(double.Hypot(expectedSlideWorld[3] - finalSlide[3],
                expectedSlideWorld[7] - finalSlide[7]), expectedSlideWorld[11] - finalSlide[11]);
            Assert.InRange(distance, 0, slide.MaximumError + 1e-10);
        }
    }

    private static double[] XmlPose(XElement element, KinematicNode template, double displacement)
    {
        double[] pose = KinematicXml.Basis(template);
        foreach (var joint in element.AncestorsAndSelf("SCType").Reverse())
        {
            double ReadTransform(string kind) =>
                (double?)joint.Element("Matrix")?.Elements()
                    .SingleOrDefault(e => (string?)e.Attribute("Type") == kind)?.Attribute("DefaultValue") ?? 0;
            var frame = template with
            {
                Rotation = [ReadTransform("TRotateX"), ReadTransform("TRotateY"), ReadTransform("TRotateZ")],
                Origin = [ReadTransform("TTranslateX"), ReadTransform("TTranslateY"), ReadTransform("TTranslateZ")]
            };
            pose = KinematicPoses.Multiply(pose, KinematicPoses.JointMatrix(frame, 0, false));
            if ((double?)joint.Element("Scale")?.Attribute("DefaultValue") is { } scale)
            {
                var axis = frame with { Kind = "rotary", Origin = [0, 0, 0], Direction = [0, 0, 1] };
                pose = KinematicPoses.Multiply(pose, KinematicPoses.JointMatrix(axis, scale * displacement, false));
            }
        }
        return pose;
    }

    private static void AssertMatrix(double[] expected, double[] actual)
    {
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], actual[i], 10);
    }
}
