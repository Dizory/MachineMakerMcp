using System.Text;
using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class KinematicPathTests
{
    [Fact]
    public async Task BothChecksFollowTheCoupledRobotAcrossTheSegment()
    {
        double[][] points = [[0, 0, 0], [1, 0, 0], [0, 1, 0], [0, 0, 1]];
        int[][] faces = [[0, 2, 1], [0, 1, 3], [0, 3, 2], [1, 2, 3]];
        var triangles = faces.Select((face, i) =>
            new StepFacets.Triangle(51 + i, face, face.Select(index => points[index]).ToArray())).ToArray();
        byte[] osd = StepFacetImage.Encode(new([81, 82], 12, 100, triangles), default);
        byte[] ch = CreateCh(points, faces);
        var dir = Directory.CreateTempSubdirectory("mm-robot-contact-");
        try
        {
            string path = Path.Combine(dir.FullName, "body.osd"), chPath = Path.Combine(dir.FullName, "body.ch");
            File.WriteAllBytes(path, osd);
            File.WriteAllBytes(chPath, ch);
            var image = new { path, sha256 = OsdTools.Hash(osd) };
            var nodes = new List<object> { new { id = "Base", kind = "base" } };
            for (int i = 1; i <= 3; i++)
                nodes.Add(new { id = "Joint" + i, parent = i == 1 ? "Base" : "Joint" + (i - 1),
                    kind = "rotary", address = "A" + i, min = -180, max = 180, direction = new[] { 0, 0, 1 } });
            nodes.Add(new { id = "Moving", parent = "Joint3", kind = "fixed", origin = new[] { 10, 0, 0 }, image });
            nodes.Add(new { id = "Fixed", parent = "Base", kind = "fixed", origin = new[] { 10, 0, 0 }, image });
            var definition = JsonSerializer.SerializeToElement(new { name = "Palletizer", group = "Robot", nodes });
            var input = JsonSerializer.SerializeToElement(new { model = "Palletizing" });
            // J3 = -90 + J2. The arms line up only at the midpoint (J2 = 45).
            var samples = JsonSerializer.SerializeToElement(new[] { new { A2 = 30, A3 = -90 }, new { A2 = 60, A3 = -90 } });
            string hash = OsdTools.Hash(ch);
            KinematicPathBody a = new("Moving", chPath, hash), b = new("Fixed", chPath, hash);
            using var pair = JsonDocument.Parse(await OsdTools.CheckKinematicPath(definition, a, b, samples,
                continuous: true, robotInput: input));
            Assert.All(pair.RootElement.GetProperty("samples").EnumerateArray(),
                sample => Assert.Equal("separated", sample.GetProperty("status").GetString()));
            Assert.Equal("overlap", pair.RootElement.GetProperty("sweep").GetProperty("segments")[0].GetProperty("status").GetString());
            using var scan = JsonDocument.Parse(await OsdTools.CheckKinematicCollisions(definition, [a,b], samples,
                continuous: true, robotInput: input));
            Assert.Equal("overlap", scan.RootElement.GetProperty("status").GetString());
            Assert.Equal(1, scan.RootElement.GetProperty("robotJointConversion").GetProperty("coefficients").GetProperty("j23").GetDouble());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task AllPairsScanReportsInteriorContactDescendantExclusionAndMissingHull()
    {
        double[][] points = [[0, 0, 0], [1, 0, 0], [0, 1, 0], [0, 0, 1]];
        int[][] faces = [[0, 2, 1], [0, 1, 3], [0, 3, 2], [1, 2, 3]];
        var triangles = faces.Select((face, i) =>
            new StepFacets.Triangle(51 + i, face, face.Select(index => points[index]).ToArray())).ToArray();
        byte[] osd = StepFacetImage.Encode(new([81, 82], 12, 100, triangles), default);
        byte[] ch = CreateCh(points, faces);
        var dir = Directory.CreateTempSubdirectory("mm-all-pairs-");
        string path = Path.Combine(dir.FullName, "body.osd"), chPath = Path.Combine(dir.FullName, "body.ch");
        try
        {
            await File.WriteAllBytesAsync(path, osd);
            await File.WriteAllBytesAsync(chPath, ch);
            var image = new { path, sha256 = OsdTools.Hash(osd) };
            string chSha256 = OsdTools.Hash(ch);
            var args = JsonSerializer.SerializeToNode(new
            {
                definition = new
                {
                    name = "All pairs",
                    nodes = new object[]
                    {
                        new { id = "Base", kind = "base" },
                        new { id = "Slide", parent = "Base", kind = "linear", address = "X",
                            direction = new[] { 1,0,0 }, min = -10, max = 10 },
                        new { id = "Moving", parent = "Slide", kind = "fixed", image },
                        new { id = "Fixed", parent = "Base", kind = "fixed", image },
                        new { id = "Branch", parent = "Base", kind = "fixed" },
                        new { id = "NoHull", parent = "Branch", kind = "fixed", image }
                    },
                    collisionPairs = new[] { new { node1 = "Branch", node2 = "Slide", withChildren1 = true, withChildren2 = true } }
                },
                bodies = new[] { new { nodeId = "Moving", chPath, chSha256 }, new { nodeId = "Fixed", chPath, chSha256 } },
                samples = new[] { new { X = -4 }, new { X = 6 } },
                continuous = true
            })!;
            await SwissNativeServer.Run(async call =>
            {
                var report = await call("check_kinematic_collisions", args);
                Assert.Equal("overlap", (string?)report["status"]);
                Assert.False((bool)report["coverageComplete"]!);
                Assert.False((bool)report["separationProven"]!);
                Assert.Equal("NoHull", (string?)report["missingChNodes"]![0]);
                Assert.Equal(1, (int)report["pairs"]!["uncovered"]!);
                Assert.Equal(1, (int)report["pairs"]!["excluded"]!);
                Assert.Equal(1, (int)report["pairs"]!["overlap"]!);
                Assert.Equal(0, (int)report["details"]![0]!["segment"]!);
            });
        }
        finally
        {
            File.Delete(path);
            File.Delete(chPath);
            dir.Delete();
        }
    }

    [Fact]
    public async Task ContinuousPathChecksTranslationAndTheInteriorOfARotatingSweepOverStdio()
    {
        double[][] points = [[0, 0, 0], [1, 0, 0], [0, 1, 0], [0, 0, 1]];
        int[][] faces = [[0, 2, 1], [0, 1, 3], [0, 3, 2], [1, 2, 3]];
        var triangles = faces.Select((face, i) =>
            new StepFacets.Triangle(51 + i, face, face.Select(index => points[index]).ToArray())).ToArray();
        byte[] osd = StepFacetImage.Encode(new([81, 82], 12, 100, triangles), default);
        byte[] ch = CreateCh(points, faces);
        var dir = Directory.CreateTempSubdirectory("mm-sweep-");
        try
        {
            string path = Path.Combine(dir.FullName, "body.osd"), chPath = Path.Combine(dir.FullName, "body.ch");
            await File.WriteAllBytesAsync(path, osd);
            await File.WriteAllBytesAsync(chPath, ch);
            var image = new { path, sha256 = OsdTools.Hash(osd) };
            string chSha256 = OsdTools.Hash(ch);
            await SwissNativeServer.Run(async call =>
            {
                var args = JsonSerializer.SerializeToNode(new
                {
                    definition = new
                    {
                        name = "Rotary fixture",
                        nodes = new object[]
                        {
                            new { id = "Base", kind = "base" },
                            new { id = "Slide", parent = "Base", kind = "linear", address = "X",
                                direction = new[] { 1,0,0 }, min = -10, max = 10 },
                            new { id = "Joint", parent = "Slide", kind = "rotary", address = "C",
                                direction = new[] { 0,0,1 }, min = -90, max = 360 },
                            new { id = "Tip", parent = "Joint", kind = "fixed", origin = new[] { 10,0,0 }, image },
                            new { id = "Obstacle", parent = "Base", kind = "fixed", origin = new[] { 10,0,0 }, image }
                        }
                    },
                    firstBody = new { nodeId = "Tip", chPath, chSha256 },
                    secondBody = new { nodeId = "Obstacle", chPath, chSha256 },
                    samples = new[] { new { X = -4, C = 0 }, new { X = 6, C = 0 }, new { X = 6, C = 90 },
                        new { X = 0, C = 90 }, new { X = 0, C = -30 } },
                    continuous = true
                })!;
                var report = await call("check_kinematic_path", args);
                Assert.All(report["samples"]!.AsArray(), p => Assert.Equal("separated", (string?)p!["status"]));
                var segments = report["sweep"]!["segments"]!.AsArray();
                Assert.Equal(new[] { "overlap", "separated", "separated", "overlap" },
                    segments.Select(p => (string?)p!["status"]));
                Assert.Equal(0.4, (double)segments[0]!["witnessFraction"]!, 8);
                Assert.Equal(0.75, (double)segments[3]!["witnessFraction"]!, 8);
                Assert.False((bool)report["sweep"]!["separationProven"]!);
                Assert.False((bool)report["sampledOnly"]!);
                Assert.False((bool)report["camVerified"]!);
            });
        }
        finally
        {
            File.Delete(Path.Combine(dir.FullName, "body.osd"));
            File.Delete(Path.Combine(dir.FullName, "body.ch"));
            dir.Delete();
        }
    }

    [Fact]
    public async Task DiscoversFirstOverlapInMachineHomeFrameAndReportsDescendantExclusion()
    {
        double[][] points = [[0, 0, 0], [1, 0, 0], [0, 1, 0], [0, 0, 1]];
        int[][] faces = [[0, 2, 1], [0, 1, 3], [0, 3, 2], [1, 2, 3]];
        var triangles = faces.Select((face, i) =>
            new StepFacets.Triangle(51 + i, face, face.Select(index => points[index]).ToArray())).ToArray();
        byte[] osd = StepFacetImage.Encode(new([81, 82], 12, 100, triangles), default);
        byte[] ch = CreateCh(points, faces);
        var directory = Directory.CreateTempSubdirectory("mm-path-");
        try
        {
            string osdPath = Path.Combine(directory.FullName, "body.osd");
            string chPath = Path.Combine(directory.FullName, "body.ch");
            await File.WriteAllBytesAsync(osdPath, osd);
            await File.WriteAllBytesAsync(chPath, ch);
            var definition = JsonSerializer.SerializeToElement(new
            {
                name = "Synthetic path",
                nodes = new object[]
                {
                    new { id = "Base", kind = "base" },
                    new { id = "Slide", parent = "Base", kind = "linear", address = "X",
                        direction = new[] { 1, 0, 0 }, min = 0, max = 11, home = 5 },
                    new { id = "Moving", parent = "Slide", kind = "fixed",
                        image = new { path = osdPath, sha256 = OsdTools.Hash(osd), frame = "machineHome" } },
                    new { id = "Fixed", parent = "Base", kind = "fixed",
                        image = new { path = osdPath, sha256 = OsdTools.Hash(osd) } }
                },
                collisionPairs = new[] { new { node1 = "Fixed", node2 = "Slide", withChildren2 = true } }
            });
            using var samples = JsonDocument.Parse("""[{"X":11},{"X":6},{}]""");
            string digest = OsdTools.Hash(ch);
            string json = await OsdTools.CheckKinematicPath(definition,
                new("Moving", chPath, digest), new("Fixed", chPath, digest), samples.RootElement);
            using var report = JsonDocument.Parse(json);
            var result = report.RootElement;
            Assert.True(result.GetProperty("excludedByDefinition").GetBoolean());
            Assert.True(result.GetProperty("sampledOnly").GetBoolean());
            Assert.False(result.GetProperty("camVerified").GetBoolean());
            Assert.Equal(2, result.GetProperty("firstOverlapSample").GetInt32());
            Assert.Equal(1, result.GetProperty("firstWithinToleranceSample").GetInt32());
            Assert.Equal(new[] { "separated", "within_tolerance", "overlap" },
                result.GetProperty("samples").EnumerateArray().Select(pose => pose.GetProperty("status").GetString()));
            // In a generated CH the conversion to the node frame is already baked into its vertices.
            byte[] placed = OsdRigid.Apply(osd, [1,0,0,-5, 0,1,0,0, 0,0,1,0, 0,0,0,1], default);
            var localCh = CreateCh(points.Select(p => new[] { p[0] - 5, p[1], p[2] }).ToArray(), faces, -5);
            string localPath = Path.Combine(directory.FullName, "local.ch");
            await File.WriteAllBytesAsync(localPath, localCh);
            await SwissNativeServer.Run(async call =>
            {
                var args = JsonSerializer.SerializeToNode(new
                {
                    definition, firstBody = new { nodeId = "Moving", chPath = localPath,
                        chSha256 = OsdTools.Hash(localCh), draftOsdSha256 = OsdTools.Hash(placed) },
                    secondBody = new { nodeId = "Fixed", chPath, chSha256 = digest },
                    samples = new[] { new { X = 5 } }
                })!;
                var reply = await call("check_kinematic_path", args);
                Assert.Equal("overlap", (string?)reply["samples"]![0]!["status"]);
            });
        }
        finally
        {
            File.Delete(Path.Combine(directory.FullName, "body.osd"));
            File.Delete(Path.Combine(directory.FullName, "body.ch"));
            File.Delete(Path.Combine(directory.FullName, "local.ch"));
            directory.Delete();
        }
    }

    private static byte[] CreateCh(double[][] points, int[][] faces, double x = 0)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.ASCII);
        var title = "SprutCAM: CH stream file (version 1.00)"u8;
        writer.Write((byte)title.Length);
        writer.Write(title);
        writer.Write(new byte[100 - title.Length]);
        writer.Write(1);
        writer.Write((byte)1);
        for (int i = 0; i < 16; i++) writer.Write(i == 12 ? x : i % 5 == 0 ? 1d : 0d);
        writer.Write((byte)0);
        foreach (var point in points)
        {
            writer.Write((byte)3);
            foreach (var coordinate in point) writer.Write(coordinate);
        }
        foreach (var face in faces)
        {
            writer.Write((byte)5);
            foreach (var index in face) writer.Write(index);
        }
        writer.Write((byte)2);
        return buffer.ToArray();
    }
}
