using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class OsdStandaloneTests
{
    // Shared, synthetic reference from Research/tools/osd_exchange_fixture.py, no vendor data.
    private static byte[] Tetrahedron()
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("+ The CAM: OpenGL stream file (version 2.00)"u8);
        buffer.Position = 101;
        writer.Write(2);
        writer.Write((byte)6);
        foreach (double value in new double[] { 1, 2, 3, 6, 9, 14, 0, 0 }) writer.Write(value);
        writer.Write((byte)7);
        foreach (double value in new double[] { 0,1,0,0, -1,0,0,0, 0,0,1,0, 20,-30,50,1 }) writer.Write(value);
        writer.Write((byte)4);
        writer.Write(.25f);
        writer.Write(.75f);
        writer.Write(.5f);
        writer.Write((byte)0);
        writer.Write(4);
        float[][] points = [[1,2,3], [6,2,3], [1,9,3], [1,2,14]];
        foreach (int i in new int[] { 0,2,1, 0,1,3, 0,3,2, 1,2,3 })
        {
            writer.Write((byte)3);
            foreach (float coordinate in points[i]) writer.Write(coordinate);
        }
        writer.Write((byte)1);
        writer.Write((byte)8);
        foreach (double value in new double[] { 1,2,3, 0,0,1 }) writer.Write(value);
        return buffer.ToArray();
    }

    // One session with neither MachineMaker nor an external CAD or Python executable on its PATH.
    [Fact]
    public async Task RunsGeometryPipelineWithoutPlugins()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("mm-independent-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var token = timeout.Token;
            var server = Environment.GetEnvironmentVariable("MM_TEST_SERVER") ?? typeof(OsdTools).Assembly.Location;
            string missing = Path.Combine(folder.FullName, "absent");
            string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
            await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
            {
                Name = "Built-in OSD pipeline", Command = "dotnet", Arguments = [server],
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["MM19_HOME"] = missing, ["MM_CAM_EXE"] = "", ["PATH"] = Path.GetDirectoryName(dotnet),
                    ["TEMP"] = folder.FullName, ["TMP"] = folder.FullName
                }
            }), cancellationToken: token);

            async Task<JsonElement> Call(string method, object args, string? error = null)
            {
                var response = await client.CallToolAsync(method,
                    JsonSerializer.SerializeToElement(args).Deserialize<Dictionary<string, object?>>(),
                    cancellationToken: token);
                var json = Assert.Single(response.Content.OfType<TextContentBlock>()).Text!;
                if (error != null)
                {
                    Assert.True(response.IsError);
                    Assert.Contains(error, json);
                    return default;
                }
                Assert.False(response.IsError == true, json);
                return JsonSerializer.Deserialize<JsonElement>(json);
            }

            var status = await Call("machine_status", new { });
            Assert.False(status.GetProperty("readerAvailable").GetBoolean());
            byte[] tetra = Tetrahedron();
            const string digest = "17184c06def304ae57bf65e7c88dfc8070157448e8fa8e22a859aa9301df0733";
            Assert.Equal(digest, OsdTools.Hash(tetra));
            // Same three records as Research/tools/osd_snap_fixture.py.
            string allSnaps = Path.Combine(folder.FullName, "snaps.osd");
            using (var file = new BinaryWriter(File.Create(allSnaps)))
            {
                file.Write(tetra, 0, 474);
                file.Write((byte)8);
                foreach (double value in new double[] {1,2,3, 1,0,0}) file.Write(value);
                file.Write((byte)9);
                foreach (double value in new double[] {1,2,3, 1,2,14, 0,1,0}) file.Write(value);
                file.Write((byte)10);
                foreach (double value in new double[] {1,2,3, 0,0,1, 5, 6,2,3, 1,7,3}) file.Write(value);
            }
            const string snapsDigest = "f0bfa45f3e60d7e44fb7fe05251507ca8b73e8272b906a7b47ee5b62624708eb";
            var local = await Call("inspect_osd_snaps", new { path = allSnaps, snapCount = 1 });
            Assert.Equal(snapsDigest, local.GetProperty("sourceSha256").GetString());
            Assert.Equal(1, local.GetProperty("nextSnap").GetInt32());
            var point = local.GetProperty("records")[0];
            Assert.Equal(474, point.GetProperty("offset").GetInt32());
            Assert.Equal(new double[] {-1,0,0}, point.GetProperty("readerNormal").Deserialize<double[]>());
            var next = await Call("inspect_osd_snaps", new
            {
                path = allSnaps, sourceSha256 = snapsDigest, firstSnap = 1, placed = true
            });
            Assert.Equal(JsonValueKind.Null, next.GetProperty("nextSnap").ValueKind);
            var line = next.GetProperty("records")[0];
            Assert.Equal(new double[] {1,0,0}, line.GetProperty("readerNormal").Deserialize<double[]>());
            Assert.Equal(new double[] {18,-29,64}, line.GetProperty("geometry").GetProperty("end").Deserialize<double[]>());
            var arc = next.GetProperty("records")[1].GetProperty("geometry");
            Assert.Equal(new double[] {18,-29,53}, arc.GetProperty("center").Deserialize<double[]>());
            Assert.Equal(new double[] {18,-24,53}, arc.GetProperty("start").Deserialize<double[]>());
            Assert.Equal(new double[] {13,-29,53}, arc.GetProperty("end").Deserialize<double[]>());
            Assert.Equal(5d, arc.GetProperty("radius").GetDouble());
            await Call("inspect_osd_snaps", new { path = allSnaps, snapCount = 513 }, "OSD_PAGE_RANGE");
            await Call("inspect_osd_snaps", new { path = allSnaps, firstSnap = 4 }, "OSD_PAGE_RANGE");
            await Call("inspect_osd_snaps", new { path = allSnaps, sourceSha256 = digest }, "OSD_DIGEST_MISMATCH");
            await VerifyRigidTransform();

            async Task VerifyRigidTransform()
            {
                double[] deltaRowMajor = [
                    1, 0, 0, 7,
                    0, 0, -1, -11,
                    0, 1, 0, 13,
                    0, 0, 0, 1
                ];
                var original = await File.ReadAllBytesAsync(allSnaps, token);
                var movedSnaps = await Call("transform_osd", new
                {
                    path = allSnaps, sourceSha256 = snapsDigest, deltaRowMajor
                });
                Assert.Equal("transform", movedSnaps.GetProperty("action").GetString());
                Assert.Equal(3, movedSnaps.GetProperty("snapCount").GetInt32());
                Assert.False(movedSnaps.GetProperty("rebuilt").GetBoolean());
                Assert.False(movedSnaps.GetProperty("requiresReview").GetBoolean());
                string movedSnapsPath = movedSnaps.GetProperty("path").GetString()!;
                string movedSnapsHash = movedSnaps.GetProperty("sha256").GetString()!;
                Assert.Equal("0ad2e3d523d0650dc7f7978508f004918bceabe8bdb0033b490582250541c9d5", movedSnapsHash);
                byte[] movedBytes = await File.ReadAllBytesAsync(movedSnapsPath, token);
                Assert.Equal(original[..171], movedBytes[..171]);
                Assert.Equal(original[299..], movedBytes[299..]);

                var placedSnaps = await Call("inspect_osd_snaps", new
                {
                    path = movedSnapsPath, sourceSha256 = movedSnapsHash, placed = true
                });
                var records = placedSnaps.GetProperty("records");
                Assert.Equal(3, records.GetArrayLength());
                // (18, -29, 53) rotates to (18, -53, -29) before adding the translation.
                var geometry = records[0].GetProperty("geometry");
                Assert.Equal(new double[] { 25, -64, -16 }, geometry.GetProperty("position").Deserialize<double[]>());
                Assert.Equal(new double[] { 0, 0, 1 }, geometry.GetProperty("normal").Deserialize<double[]>());
                Assert.Equal(new double[] { 0, 0, -1 }, records[0].GetProperty("readerNormal").Deserialize<double[]>());

                var movedSc = await Call("export_osd_to_sc", new
                {
                    path = movedSnapsPath, sourceSha256 = movedSnapsHash, units = "mm"
                });
                string movedScPath = movedSc.GetProperty("path").GetString()!;
                string movedScHash = movedSc.GetProperty("sha256").GetString()!;
                string originalPath = allSnaps;
                string originalSha256 = snapsDigest;
                var restoredSnaps = await Call("import_sc_to_osd", new
                {
                    path = movedScPath, sourceSha256 = movedScHash, originalPath, originalSha256, deltaRowMajor
                });
                Assert.Equal("preserve-transformed", restoredSnaps.GetProperty("action").GetString());
                Assert.Equal(3, restoredSnaps.GetProperty("snapCount").GetInt32());
                Assert.False(restoredSnaps.GetProperty("rebuilt").GetBoolean());
                Assert.False(restoredSnaps.GetProperty("requiresReview").GetBoolean());
                Assert.Equal(movedBytes, await File.ReadAllBytesAsync(restoredSnaps.GetProperty("path").GetString()!, token));

                const string mismatch = "OSD_TRANSFORM_MISMATCH";
                double[] wrongRotation = [1, 0, 0, 7, 0, 0, 1, -11, 0, -1, 0, 13, 0, 0, 0, 1];
                double[] identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
                foreach (var wrongDelta in new[] { wrongRotation, identity })
                    await Call("import_sc_to_osd", new
                    {
                        path = movedScPath, sourceSha256 = movedScHash, originalPath, originalSha256, deltaRowMajor = wrongDelta
                    }, mismatch);
                // This surface would take the preserve-original path if no delta were supplied.
                var originalSc = await Call("export_osd_to_sc", new { path = allSnaps, sourceSha256 = snapsDigest, units = "mm" });
                await Call("import_sc_to_osd", new
                {
                    path = originalSc.GetProperty("path"), sourceSha256 = originalSc.GetProperty("sha256"),
                    originalPath, originalSha256, deltaRowMajor
                }, mismatch);
                await Call("import_sc_to_osd", new
                {
                    path = movedScPath, sourceSha256 = movedScHash, deltaRowMajor
                }, "OSD_ORIGINAL_PAIR");
                await Call("import_sc_to_osd", new
                {
                    path = movedScPath, sourceSha256 = movedScHash, originalPath, originalSha256,
                    deltaRowMajor, color = new[] { .25, .75, .5 }
                }, "OSD_PRESERVE_STYLE_CONFLICT");
                await Call("import_sc_to_osd", new
                {
                    path = movedScPath, sourceSha256 = movedScHash, originalPath, originalSha256,
                    deltaRowMajor, signature = "SprutCAM"
                }, "OSD_PRESERVE_STYLE_CONFLICT");
                foreach (double x in new[] { 2d, -1d })
                {
                    double[] invalidDelta = (double[])deltaRowMajor.Clone();
                    invalidDelta[0] = x;
                    await Call("transform_osd", new
                    {
                        path = allSnaps, sourceSha256 = snapsDigest, deltaRowMajor = invalidDelta
                    }, "OSD_DELTA_MATRIX");
                    await Call("import_sc_to_osd", new
                    {
                        path = movedScPath, sourceSha256 = movedScHash, originalPath, originalSha256,
                        deltaRowMajor = invalidDelta
                    }, "OSD_DELTA_MATRIX");
                }
                await Call("transform_osd", new { path = allSnaps, sourceSha256 = digest, deltaRowMajor }, "OSD_DIGEST_MISMATCH");
                await Call("import_sc_to_osd", new
                {
                    path = movedScPath, sourceSha256 = digest, originalPath, originalSha256, deltaRowMajor
                }, "OSD_DIGEST_MISMATCH");
                await Call("import_sc_to_osd", new
                {
                    path = movedScPath, sourceSha256 = movedScHash, originalPath, originalSha256 = digest, deltaRowMajor
                }, "OSD_DIGEST_MISMATCH");
            }

            string reference = Path.Combine(folder.FullName, "tetra.osd");
            await File.WriteAllBytesAsync(reference, tetra, token);
            var exported = await Call("export_osd_to_sc", new { path = reference, sourceSha256 = digest, units = "mm" });
            var returned = await Call("import_sc_to_osd", new
            {
                path = exported.GetProperty("path"), sourceSha256 = exported.GetProperty("sha256"),
                originalPath = reference, originalSha256 = digest
            });
            Assert.Equal(tetra, await File.ReadAllBytesAsync(returned.GetProperty("path").GetString()!, token));
            Assert.Equal(1, returned.GetProperty("snapCount").GetInt32());
            var placedMesh = OsdScContainer.Decode(await File.ReadAllBytesAsync(exported.GetProperty("path").GetString()!, token), token);
            double[][] expected = [[18,-29,53], [18,-24,53], [11,-29,53], [18,-29,64]];
            int[] order = [0,2,1, 0,1,3, 0,3,2, 1,2,3];
            Assert.Equal(4, placedMesh.Triangles.Length);
            for (int i = 0; i < order.Length; i++)
                Assert.Equal(expected[order[i]], placedMesh.Vertices[placedMesh.Triangles[i/3][i%3]]);
            double[][] vertices =
            [
                [0,0,0], [10,0,0], [10,10,0], [0,10,0],
                [0,0,10], [10,0,10], [10,10,10], [0,10,10]
            ];
            int[][] triangles =
            [
                [0,2,1], [0,3,2], [4,5,6], [4,6,7], [0,1,5], [0,5,4],
                [1,2,6], [1,6,5], [2,3,7], [2,7,6], [3,0,4], [3,4,7]
            ];
            var box = await Call("create_osd_mesh", new { vertices, triangles, signature = "SprutCAM" });
            string output = box.GetProperty("path").GetString()!;
            Assert.StartsWith(folder.FullName, output);
            // Add one of each Snap type to the private fixture.
            var raw = (await File.ReadAllBytesAsync(output, token)).ToList();
            foreach (var (opcode, len) in new[] { (8, 48), (9, 72), (10, 104) })
            {
                raw.Add((byte)opcode);
                for (int j = 0; j < len / sizeof(double); j++)
                    raw.AddRange(BitConverter.GetBytes(j + 0.125 * opcode));
            }
            string path = Path.Combine(folder.FullName, "source.osd");
            await File.WriteAllBytesAsync(path, raw.ToArray(), token);
            var view = await Call("inspect_osd_mesh", new { path, firstTriangle = 2, triangleCount = 1 });
            Assert.Equal(12, view.GetProperty("triangleCount").GetInt32());
            Assert.Equal(3, view.GetProperty("snapCount").GetInt32());
            Assert.Equal(3, view.GetProperty("nextTriangle").GetInt32());
            Assert.Equal(3, view.GetProperty("vertices").GetArrayLength());
            var sourceSha256 = view.GetProperty("sourceSha256").GetString();
            int[] delta = [20, -30, 50];
            await Call("translate_osd", new { path, sourceSha256 = new string('0', 64), delta }, "OSD_DIGEST_MISMATCH");
            var moved = await Call("translate_osd", new { path, sourceSha256, delta });
            string movedPath = moved.GetProperty("path").GetString()!;
            string movedHash = moved.GetProperty("sha256").GetString()!;
            byte[] placed = await File.ReadAllBytesAsync(movedPath, token);
            Assert.Equal(raw.Take(267), placed.Take(267));
            Assert.Equal(raw.Skip(291), placed.Skip(291));
            Assert.Equal(3, moved.GetProperty("snapCount").GetInt32());
            var trimmed = await Call("trim_osd", new { path = movedPath, sourceSha256 = movedHash, axis = "x", minimum = 3 });
            Assert.Equal(new[] { 23, -30, 50 }, trimmed.GetProperty("min").Deserialize<int[]>());
            Assert.Equal(3, trimmed.GetProperty("previousSnaps").GetInt32());
            Assert.Equal(0, trimmed.GetProperty("snapCount").GetInt32());
            var sc = await Call("export_osd_to_sc", new { path = movedPath, sourceSha256 = movedHash, units = "mm" });
            var scPath = sc.GetProperty("path").GetString()!;
            var scHash = sc.GetProperty("sha256").GetString()!;
            var restored = await Call("import_sc_to_osd", new
            {
                path = scPath, sourceSha256 = scHash, originalPath = movedPath, originalSha256 = movedHash
            });
            Assert.Equal("preserve-original", restored.GetProperty("action").GetString());
            Assert.Equal(placed, await File.ReadAllBytesAsync(restored.GetProperty("path").GetString()!, token));
            var changed = await Call("import_sc_to_osd", new
            {
                path = scPath, sourceSha256 = scHash, originalPath = path, originalSha256 = sourceSha256
            });
            Assert.True(changed.GetProperty("requiresReview").GetBoolean());
            Assert.Equal(3, changed.GetProperty("previousSnaps").GetInt32());
            Assert.Equal(0, changed.GetProperty("snapCount").GetInt32());
            var rebuilt = await Call("import_sc_to_osd", new { path = scPath, sourceSha256 = scHash });
            var compared = await Call("compare_osd_placement", new
            {
                beforePath = movedPath, beforeSha256 = movedHash,
                afterPath = rebuilt.GetProperty("path"), afterSha256 = rebuilt.GetProperty("sha256")
            });
            Assert.True(compared.GetProperty("sameOrderedSurfaceF32").GetBoolean());
            Assert.True(compared.GetProperty("snapCountChanged").GetBoolean());
            Assert.False(compared.GetProperty("sameOrderedPlacedSnaps").GetBoolean());
            var relocated = await Call("compare_osd_placement", new
            {
                beforePath = path, beforeSha256 = sourceSha256, afterPath = movedPath, afterSha256 = movedHash
            });
            Assert.True(relocated.GetProperty("sameRawSnaps").GetBoolean());
            Assert.False(relocated.GetProperty("sameOrderedPlacedSnaps").GetBoolean());
            Assert.False(compared.GetProperty("sameMatrix").GetBoolean());

            string empty = Path.Combine(folder.FullName, "empty.osd");
            await File.WriteAllBytesAsync(empty, placed[..299], token);
            var item = new { path, sourceSha256 };
            var axis = new { path = empty, sourceSha256 = OsdTools.Hash(placed[..299]), allowEmptyAxis = true };
            var package = await Call("create_osd_package", new { items = new object[] { item, axis, item }, units = "mm" });
            Assert.Equal("EMPTY_AXIS", package.GetProperty("entries")[1].GetProperty("status").GetString());
            var manifest = package.GetProperty("manifestPath").GetString()!;
            Assert.Equal(placed[..299], await File.ReadAllBytesAsync(Path.Combine(Path.GetDirectoryName(manifest)!, "part-0002.osd"), token));
            string xml = Path.Combine(folder.FullName, "model.xml");
            await File.WriteAllTextAsync(xml,
                "<Schema><X ID='X'><ImageFile DefaultValue='source.osd'/></X><Y ID='Y'><ImageFile DefaultValue='source.osd'/></Y></Schema>", token);
            var links = await Call("inspect_osd_links", new { path = xml, sourceSha256 = OsdTools.Hash(await File.ReadAllBytesAsync(xml, token)) });
            Assert.Equal(2, links.GetProperty("links")[0].GetProperty("pathReferenceCount").GetInt32());
            Assert.Equal(raw.ToArray(), await File.ReadAllBytesAsync(path, token));
        }
        finally { folder.Delete(recursive: true); }
    }
}
