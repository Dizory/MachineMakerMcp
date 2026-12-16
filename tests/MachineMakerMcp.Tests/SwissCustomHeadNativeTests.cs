using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp.Tests;

[Collection(nameof(SwissNativeServer))]
public sealed class SwissCustomHeadNativeTests
{
    [Fact]
    public Task ReassemblesCustomHeadAndAuditsSavedModelsAgainstTheIndependentPreview() =>
        SwissNativeServer.Run(async Call =>
        {
            var seed = await Call("prepare_swiss_control_example", new JsonObject { ["splitHead"] = true });
            string sourceDirectory = (string)seed["directory"]!;
            var sourceItems = new[] { "part-0002.osd", "part-0001.osd" }.Select(filename =>
            {
                string path = Path.Combine(sourceDirectory, filename);
                return new { path, sourceSha256 = Hash(path) };
            }).ToArray();
            Assert.NotEqual(sourceItems[0].sourceSha256, sourceItems[1].sourceSha256);

            var package = await Call("create_osd_package", JsonSerializer.SerializeToNode(new
            {
                items = sourceItems, units = "mm", placementFrame = "assembly-zero"
            })!);
            string manifest = (string)package["manifestPath"]!;
            string manifestHash = Hash(manifest);
            Assert.Equal(manifestHash, (string?)package["manifestSha256"]);
            var entries = package["entries"]!.AsArray();
            Assert.Equal(sourceItems.Select(item => item.sourceSha256),
                entries.Select(row => (string)row!["sourceSha256"]!));
            string fixedNode = (string)entries[1]!["nodeId"]!;
            string rotatingNode = (string)entries[0]!["nodeId"]!;

            var prepared = await Call("prepare_swiss_control_example", JsonSerializer.SerializeToNode(new
            {
                splitHead = true,
                acceptanceSetup = true,
                customHead = new
                {
                    path = manifest,
                    manifestSha256 = manifestHash,
                    setup = new
                    {
                        initialDeg = 30,
                        designDeg = 0,
                        centerInX1Mm = new[] { 12.5, -25.25, 37.75 },
                        thicknessMm = 10,
                        holderPositionsMm = new
                        {
                            lathe7 = new[] { 9.25, -40.25, 7.25 },
                            axial11 = new[] { -32, -5.25, -1.5 }
                        }
                    },
                    assemblyToX1 = new
                    {
                        frame = "X1",
                        units = "mm",
                        matrixRowMajor = new[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 }
                    },
                    bindings = new[]
                    {
                        new { nodeId = fixedNode, branch = "fixed" },
                        new { nodeId = rotatingNode, branch = "rotating" }
                    }
                }
            })!);
            Assert.Equal("customHead", (string?)prepared["source"]);
            var preview = await Call("preview_swiss_osd_package", prepared["previewArguments"]!);
            var placements = preview["placements"]!.AsArray().ToDictionary(row => (string)row!["nodeId"]!);
            Assert.Equal(2, placements.Count);
            Assert.Equal("AxisX1", (string?)placements[fixedNode]!["parentId"]);
            Assert.Equal("AxisB", (string?)placements[rotatingNode]!["parentId"]);

            var images = await Call("create_swiss_osd_images", prepared["headImageArguments"]!);
            var reference = images["headReference"]!;
            string imageDirectory = (string)images["directory"]!;
            string[] headParents = ["AxisX1", "AxisB"];
            var expectedImages = headParents.ToDictionary(parent => parent,
                parent => OsdExchange.Read(File.ReadAllBytes(Path.Combine(imageDirectory, parent + ".osd")), default, out _));
            Assert.All(expectedImages.Values, image => Assert.True(image.surfaceVertices >= 3));
            var before = images["swissHeads"]!.AsArray();
            double[] angles = [0, 30, 90];
            Assert.Equal(angles, before.Select(pose => (double)pose!["angleDeg"]!));

            var assembly = prepared["assemblyArguments"]!.DeepClone().AsObject();
            var savedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (bool generateCh in new[] { false, true })
            {
                assembly["generateCh"] = generateCh;
                var result = await Call("assemble_swiss_osd_package", assembly);
                string directory = (string)result["directory"]!;
                Assert.True(savedDirectories.Add(directory), directory);
                Assert.True((bool)result["skeleton"]!["xmlReadbackVerified"]!);
                Assert.False((bool)result["skeleton"]!["machineCoreVerified"]!);
                Assert.True((bool)result["axisComparison"]!["matches"]!);
                Assert.Equal(generateCh ? 21 : 11, result["inventory"]!["files"]!.AsArray().Count);
                if (generateCh)
                {
                    Assert.Equal(10, result["generatedCh"]!.AsArray().Count);
                    Assert.Null(result["controlChPairArguments"]);
                }

                var arguments = result["headAuditArguments"]!.DeepClone();
                Assert.Equal(Hash((string)arguments["path"]!), (string?)arguments["sourceSha256"]);
                foreach (var (parent, expected) in expectedImages)
                {
                    var actual = OsdExchange.Read(File.ReadAllBytes(Path.Combine(directory, "Images", parent + ".osd")),
                        default, out _);
                    Assert.Equal(expected.surfaceVertices, actual.surfaceVertices);
                    Assert.Equal(expected.snapCount, actual.snapCount);
                    Assert.Equal(expected.min, actual.min);
                    Assert.Equal(expected.max, actual.max);
                    Assert.Equal(expected.matrixRowMajor, actual.matrixRowMajor);
                }
                arguments["expectedSwissHead"] = reference.DeepClone();
                var audit = await Call("audit_machine_files", arguments);
                Assert.True((bool)audit["headComparison"]!["matches"]!, audit.ToJsonString());
                Assert.Empty(audit["headComparison"]!["differences"]!.AsArray());
                Assert.True((bool)audit["imageComparison"]!["matches"]!, audit.ToJsonString());
                Assert.Equal(10, (int)audit["imageComparison"]!["matchedCount"]!);
                Assert.Equal(10, (int)audit["linkCount"]!);
                foreach (var link in audit["links"]!.AsArray())
                {
                    var ch = link!["ch"]!;
                    Assert.Equal(generateCh ? "ok" : "unassigned", (string?)ch["status"]);
                    Assert.Equal(generateCh ? true : (bool?)null, (bool?)ch["matchesOsdSibling"]);
                }
                Assert.True((bool)audit["xmlAxisComparison"]!["matches"]!);
                Assert.Equal(27, (int)audit["xmlAxisComparison"]!["comparedFields"]!);
                Assert.Equal(generateCh, (bool)audit["complete"]!);

                var after = audit["swissHeads"]!.AsArray();
                Assert.Equal(angles, after.Select(pose => (double)pose!["angleDeg"]!));
                for (int i = 0; i < angles.Length; i++)
                {
                    var expected = before[i]!;
                    var actual = after[i]!;
                    Assert.Equal(angles[i], (double)actual["effectiveDeg"]!, 8);
                    CompareMatrix(expected["fixedToX1"]!, actual["fixedToX1"]!);
                    CompareMatrix(expected["rotatingToX1"]!, actual["rotatingToX1"]!);
                    foreach (string holder in new[] { "lathe7", "axial11" })
                        CompareMatrix(expected["holders"]![holder]!, actual["holders"]![holder]!);

                    CheckOrigin(actual["holders"]!["lathe7"]!, [7.25, -9.25, 40.25]);
                    if (angles[i] == 30)
                        CheckOrigin(actual["holders"]!["axial11"]!, [17.75, 1.712812921, 55.049038106]);
                    Assert.Equal("separated", (string?)actual["surfaceSeparation"]!["status"]);
                    Assert.Equal(0.5, (double)actual["surfaceSeparation"]!["gapMm"]!, 8);
                }
            }
            Assert.Equal(manifestHash, Hash(manifest));
        });

    private static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static void CompareMatrix(JsonNode expected, JsonNode actual)
    {
        var left = expected.AsArray();
        var right = actual.AsArray();
        Assert.Equal(16, left.Count);
        Assert.Equal(16, right.Count);
        for (int i = 0; i < left.Count; i++)
            Assert.InRange(Math.Abs((double)left[i]! - (double)right[i]!), 0, 1e-8);
    }

    private static void CheckOrigin(JsonNode matrix, double[] expected)
    {
        for (int i = 0; i < expected.Length; i++)
            Assert.InRange(Math.Abs(expected[i] - (double)matrix[3 + i * 4]!), 0, 1e-8);
    }
}
