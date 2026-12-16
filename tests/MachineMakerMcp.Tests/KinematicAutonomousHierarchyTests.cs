using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicAutonomousHierarchyTests
{
    [Fact]
    public void SwissLayoutsAndLayeredProfilesUseExplicitMachineTrees()
    {
        foreach (string layout in new[] { "A", "B", "C", "D", "JSL" })
        {
            string id = "Autonomous/Swiss/" + layout;
            using var seed = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id));
            var root = seed.RootElement.GetProperty("templateProfile");
            var hierarchy = JsonSerializer.SerializeToElement(new
            {
                schema = "mm.autonomous-template-hierarchy/1",
                @base = root,
                layers = new object[]
                {
                    new
                    {
                        setup = new { nodes = new[] { new { id = "AxisX2", max = 57 } } },
                        properties = new { interpolation = new { polar = true } }
                    },
                    new
                    {
                        name = "Portable Swiss",
                        setup = new { nodes = new[] { new { id = "AxisX2", min = -42 } } },
                        properties = new { toolFrame = new { format = "Quaternion" } }
                    }
                }
            });
            using var generated = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id, parentProfile: hierarchy));
            var profile = generated.RootElement.GetProperty("templateProfile");
            using var reopened = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id, parentProfile: profile));
            Assert.Equal(generated.RootElement.GetProperty("sha256").GetString(),
                reopened.RootElement.GetProperty("sha256").GetString());
            var definition = reopened.RootElement.GetProperty("definition");
            var tree = KinematicTree.ForPreview(definition, out var xml);
            Assert.Equal("Portable Swiss", tree.Name);
            Assert.Equal("AbstractMachine", (string?)xml.Root!.Element("SCType")!.Attribute("Type"));
            var axis = tree.Nodes.Single(node => node.Id == "AxisX2");
            Assert.Equal(-42d, axis.Min);
            Assert.Equal(57d, axis.Max);
            Assert.Equal(layout is "B" or "D" or "JSL" ? 1d : 0d, axis.Direction[0]);
            Assert.Equal(layout is "C" or "D", tree.Nodes.Any(node => node.Address == "Y2"));
            Assert.Equal(layout == "JSL" ? "Y1" : "X1", tree.Nodes.Single(node => node.Id == "AxisX1").Address);
            Assert.True(definition.GetProperty("machineSettings").GetProperty("interpolation").GetProperty("polar").GetBoolean());
            Assert.Equal(2, definition.GetProperty("submachines").GetArrayLength());
        }
    }

    [Fact]
    public void PortableHashAndDimensionOverridesSurviveDroppedImageBinding()
    {
        const string id = "Autonomous/AbstractWireEDMMachine";
        var sha256 = new string('a', 64);
        var setup = JsonSerializer.SerializeToElement(new
        {
            machineDimensions = new { Height = 175, Shift = 12 },
            nodes = new[]
            {
                new
                {
                    id = "UpperGuide",
                    origin = new[] { "[MachineDimensions.Shift]", "0", "[MachineDimensions.Height]" },
                    image = new { path = "synthetic.osd", sha256 }
                }
            }
        });
        using var root = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id, setup: setup));
        var result = root.RootElement;
        var portable = result.GetProperty("templateProfile");
        Assert.NotEqual(result.GetProperty("sha256").GetString(), result.GetProperty("templateProfileSha256").GetString());
        using var reopened = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id, parentProfile: portable));
        Assert.Equal(result.GetProperty("templateProfileSha256").GetString(), reopened.RootElement.GetProperty("sha256").GetString());
        using var child = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id, parentProfile: portable,
            setup: JsonSerializer.SerializeToElement(new { dimensionOverrides = new { Height = 222 } })));
        var definition = child.RootElement.GetProperty("definition");
        var guide = KinematicTree.ForPreview(definition).Nodes.Single(node => node.Id == "UpperGuide");
        Assert.Equal(new double[] { 12, 0, 222 }, guide.Origin);
        Assert.Throws<McpException>(() => OsdTools.InspectStandardTemplate(id, parentProfile: portable,
            setup: JsonSerializer.SerializeToElement(new { dimensionOverrides = new { Height = "222" } })));
    }

    [Fact]
    public void RobotPanelInputIsPortableAndValidatedAfterOverrides()
    {
        const string id = "Autonomous/AbstractArticulatedRobot";
        var addresses = Enumerable.Range(1, 6).Select(i => "A" + i).ToArray();
        var setup = JsonSerializer.SerializeToElement(new
        {
            joints = addresses.Select((address, i) => new
            {
                address,
                point = new[] { i * 10, 0, 0 },
                direction = new[] { 0, 0, 1 },
                min = -180,
                max = 180
            }),
            flange = new { point = new[] { 60, 0, 0 } }
        });
        var panel = JsonSerializer.SerializeToElement(new { model = "Robot6Axes", addresses, couplings = new { j23 = 0.25 } });
        using var root = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id, setup: setup, robotInput: panel));
        var template = root.RootElement.GetProperty("templateProfile");
        using var child = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id, parentProfile: template, name: "Robot Copy"));
        var result = child.RootElement.GetProperty("robotInput");
        Assert.Equal("Robot6Axes", result.GetProperty("model").GetString());
        Assert.Equal(0.25, result.GetProperty("couplings").GetProperty("j23").GetDouble());

        var modified = JsonSerializer.SerializeToElement(new { nodes = new[] { new { id = "Joint3", address = "R3" } } });
        Assert.Throws<McpException>(() => OsdTools.InspectStandardTemplate(id, parentProfile: template, setup: modified));
        addresses[2] = "R3";
        var replacement = JsonSerializer.SerializeToElement(new { model = "Robot6Axes", addresses });
        using var updated = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id, parentProfile: template,
            setup: modified, robotInput: replacement));
        Assert.Equal("R3", updated.RootElement.GetProperty("robotInput").GetProperty("addresses")[2].GetString());
    }
}
