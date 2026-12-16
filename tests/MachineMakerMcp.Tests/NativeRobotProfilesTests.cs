using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class NativeRobotProfilesTests
{
    [Fact]
    public async Task NativeRobotExchangePreservesDimensionsAndChecksDigest()
    {
        using var source = JsonDocument.Parse("""
            {
              "format":"generic-robot-spec", "version":1, "class":"scara4axes", "name":"SCARA dimensions",
              "plane":"zy", "dimensions":{"H1":120, "L1":210, "L2":175, "H2":32}, "inverted":[false,true],
              "base":{"mesh":"Models/Base.osd"}, "tcp":{"basedOn":"Kuka", "convention":"EulerZXZ", "axes":["Z","-X","Z"]},
              "output":{"mmm":"Export/Scara.mmm", "scheme":"Export/Scara.xml"}
            }
            """);
        using var created = JsonDocument.Parse(OsdTools.CreateRobotSpec(source.RootElement));
        string path = created.RootElement.GetProperty("path").GetString()!;
        string sha = created.RootElement.GetProperty("sha256").GetString()!;
        try
        {
            using var opened = JsonDocument.Parse(await OsdTools.InspectRobotSpec(path, sha, default));
            var actual = opened.RootElement.GetProperty("specification");
            Assert.Equal("Scara4Axes", actual.GetProperty("class").GetString());
            Assert.Equal("ZY", actual.GetProperty("plane").GetString());
            foreach (string field in new[] { "dimensions", "inverted", "base", "tcp", "output" })
                Assert.True(JsonElement.DeepEquals(source.RootElement.GetProperty(field), actual.GetProperty(field)));
            Assert.Equal("OSD_DIGEST_MISMATCH", (await Assert.ThrowsAsync<McpException>(() =>
                OsdTools.InspectRobotSpec(path, new string('0', 64), default))).Message);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }

        using var delta = JsonDocument.Parse("""{"name":"Delta","class":"Delta","joints":[]}""");
        Assert.StartsWith("ROBOT_SPEC_DELTA_UNSUPPORTED", Assert.Throws<McpException>(() => OsdTools.CreateRobotSpec(delta.RootElement)).Message);
    }

    [Fact]
    public async Task Cobot6ClassSurvivesNativeArchiveReopen()
    {
        var setup = JsonSerializer.SerializeToElement(new
        {
            joints = Enumerable.Range(0, 6).Select(i => new
            {
                point = new[] { 0, 0, i * 40 }, direction = i == 1 ? new[] { 0, 1, 0 } : new[] { 0, 0, 1 }, min = -90, max = 90
            }),
            flange = new { point = new[] { 0, 0, 240 } }
        });
        using var generated = JsonDocument.Parse(OsdTools.GenerateRobotLayout("Cobot", setup, archiveClass: "Cobot6Axes"));
        var definition = generated.RootElement.GetProperty("archiveArguments").GetProperty("definition");
        using var created = JsonDocument.Parse(await OsdTools.CreateMmmMechanism(definition, default));
        string path = created.RootElement.GetProperty("path").GetString()!;
        string sha = created.RootElement.GetProperty("sha256").GetString()!;
        try
        {
            using var reopened = JsonDocument.Parse(await OsdTools.ReopenMmmMechanism(path, sha, default));
            Assert.Equal("Cobot6Axes", reopened.RootElement.GetProperty("mechanismType").GetString());
            var exported = reopened.RootElement.GetProperty("archiveArguments").GetProperty("definition");
            Assert.Equal("Cobot6Axes", exported.GetProperty("robotClass").GetString());
            var rebuilt = await ArchiveGraph.Build(exported, false, default);
            Assert.Equal("Cobot6Axes", NativeType(rebuilt.Root));
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public async Task DeltaArchiveUsesNativePrototypeAndIndependentArmAxes()
    {
        var geometry = new KinematicDeltaGeometry(150, 45, 130, 450, [-50, -55, -60], [90, 85, 80]);
        using var generated = JsonDocument.Parse(OsdTools.GenerateNativeDeltaRobot("Delta", geometry, 80));
        var definition = generated.RootElement.GetProperty("archiveArguments").GetProperty("definition");
        var built = await ArchiveGraph.Build(definition, false, default);
        var graph = built.Root;
        Assert.Equal("Delta", NativeType(graph));
        Assert.Equal("3", Child(graph, "_armsCount").Value);
        Assert.Equal("80", Child(graph, "LowerArmWidth").Value);
        Assert.Equal(8, Child(graph, "Nodes").Elements().Count());
        var primary = Resolve(Child(graph, "_armPrototype_UpperArm"));
        var lower = Resolve(Child(graph, "_armPrototype_LowerArm"));
        Assert.Same(Resolve(Child(primary, "AxisParameters")), Resolve(Child(lower, "AxisParameters")));
        var registry = Child(graph, "m_ClonedNodes").Elements().ToArray();
        Assert.Equal(4, registry.Length);
        var arms = Child(registry.Single(entry => Resolve(Child(entry, "Key")) == primary), "Value").Elements().Select(Resolve).ToArray();
        Assert.Equal(new[] { "A2", "A3" }, arms.Select(arm => Child(Resolve(Child(arm, "AxisParameters")), "Address").Value));
        Assert.Equal("A4", Child(Resolve(Child(Resolve(Child(graph, "_rAxis")), "AxisParameters")), "Address").Value);
        var attach = Resolve(Child(graph, "_armPrototype_AttachPoint"));
        var traveler = Resolve(Child(graph, "_traveler"));
        Assert.Equal(geometry.RodMm, Length(Position(attach)), 7);
        Assert.Equal(generated.RootElement.GetProperty("design").GetProperty("centerMm")[2].GetDouble(), Position(traveler)[2], 7);
        using var created = JsonDocument.Parse(await OsdTools.CreateMmmMechanism(definition, default));
        string path = created.RootElement.GetProperty("path").GetString()!;
        string sha = created.RootElement.GetProperty("sha256").GetString()!;
        try
        {
            using var reopened = JsonDocument.Parse(await OsdTools.ReopenMmmMechanism(path, sha, default));
            var solver = reopened.RootElement.GetProperty("solverArguments");
            var recoveredGeometry = solver.GetProperty("geometry").Deserialize<KinematicDeltaGeometry>(JsonSerializerOptions.Web)!;
            Assert.Equal(geometry.PlatformRadiusMm, recoveredGeometry.PlatformRadiusMm, 7);
            Assert.Equal(geometry.RodMm, recoveredGeometry.RodMm, 7);
            using var pose = JsonDocument.Parse(OsdTools.SolveDeltaKinematics(recoveredGeometry, [10, 5, 0], platformBranch: "negative"));
            Assert.Equal("closed", pose.RootElement.GetProperty("status").GetString());
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }

        using var native = JsonDocument.Parse(AssemblyArchive.WriteNew(built with { Sources = [] }, true, default));
        string nativePath = native.RootElement.GetProperty("path").GetString()!;
        string nativeSha = native.RootElement.GetProperty("sha256").GetString()!;
        try
        {
            using var reopened = JsonDocument.Parse(await OsdTools.ReopenMmmMechanism(nativePath, nativeSha, default));
            Assert.Equal("nativeDeltaGeometry", reopened.RootElement.GetProperty("projection").GetString());
            Assert.Equal("closed", reopened.RootElement.GetProperty("designPose").GetProperty("status").GetString());
            Assert.Equal(new[] { "A1", "A2", "A3" }, reopened.RootElement.GetProperty("axisMapping").EnumerateArray()
                .Select(item => item.GetProperty("address").GetString()));
        }
        finally { Directory.Delete(Path.GetDirectoryName(nativePath)!, true); }

        XElement Resolve(XElement element) => element.Attribute(Serialization + "Ref") is { } reference
            ? graph.DescendantsAndSelf().Single(candidate => (string?)candidate.Attribute(Serialization + "Id") == reference.Value)
            : element;
    }

    [Theory]
    [InlineData("Robot6AxesHeavyDuty", 6, "Joint2_1", "Joint3")]
    [InlineData("Robot6AxesFlexibleHeavyDuty", 6, "Joint2_2", "Joint2")]
    [InlineData("Palletizing", 4, "HorizontalLock_J3", "Joint3")]
    public async Task ReopensSpecializedNativeGraphWithoutMcpData(string type, int count, string follower, string driver)
    {
        var setup = JsonSerializer.SerializeToElement(new
        {
            joints = Enumerable.Range(1, count).Select(i => new
            {
                point = new[] { i * 10, 0, 0 }, direction = new[] { 0, 0, 1 }, min = -80, max = 80
            }),
            flange = new { point = new[] { 70, 0, 0 } },
            links = type == "Palletizing"
                ? (object)new { horizontalYoke = new { point = new[] { 25, 1, 0 } }, horizontalLock = new { point = new[] { 34, 3, 0 } } }
                : new { joint21 = new { point = new[] { 23, 1, 0 } }, joint22 = new { point = new[] { 34, 3, 0 } } }
        });
        using var generated = JsonDocument.Parse(OsdTools.GenerateSpecializedRobotLayout("Native model", type, setup));
        var definition = generated.RootElement.GetProperty("archiveArguments").GetProperty("definition");
        var built = await ArchiveGraph.Build(definition, false, default);
        using var created = JsonDocument.Parse(AssemblyArchive.WriteNew(built with { Sources = [] }, true, default));
        string path = created.RootElement.GetProperty("path").GetString()!;
        string sha = created.RootElement.GetProperty("sha256").GetString()!;
        try
        {
            using var reopened = JsonDocument.Parse(await OsdTools.ReopenMmmMechanism(path, sha, default));
            Assert.Equal(type, reopened.RootElement.GetProperty("robotProfile").GetProperty("robotClass").GetString());
            var imported = KinematicTree.ForPreview(reopened.RootElement.GetProperty("draftArguments").GetProperty("definition"));
            Assert.Equal(driver, imported.Nodes.Single(node => node.Id == follower).Drive?.Source);
            Assert.Equal(count, imported.Nodes.Count(node => node.Address != null));
            Assert.Contains(imported.Nodes, node => node.Id == "Flange" && node.Parent == "Joint" + count);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    private static readonly XNamespace Serialization = "http://schemas.microsoft.com/2003/10/Serialization/";
    private static string NativeType(XElement element) => element.Attributes().Single(attribute => attribute.Name.LocalName == "type").Value.Split(':')[^1];
    private static XElement Child(XElement element, string name) => element.Elements().Single(child => child.Name.LocalName == name);
    private static double[] Position(XElement part) => new[] { "x", "y", "z" }.Select(axis => (double)Child(Child(Child(part, "Location"), "Position"), axis)).ToArray();
    private static double Length(double[] value) => Math.Sqrt(value.Sum(x => x * x));
}
