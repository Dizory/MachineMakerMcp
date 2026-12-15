using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissNativeTravelTests
{
    private sealed class NativeFactAttribute : FactAttribute
    {
        public NativeFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("MM_TEST_SWISS_NATIVE") != "1")
                Skip = "Set MM_TEST_SWISS_NATIVE=1, MM19_HOME and MM_CAM_EXE to test installed MachineCore.";
        }
    }

    [NativeFact]
    public async Task RoundTripsLinearTravelThroughMachineCoreAndAuditsTheFinalXml()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var folder = Directory.CreateTempSubdirectory("mm-native-travel-");
        try
        {
            await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
            {
                Name = "Swiss travel", Command = "dotnet", Arguments = [typeof(OsdTools).Assembly.Location],
                WorkingDirectory = folder.FullName,
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["TEMP"] = folder.FullName, ["TMP"] = folder.FullName, ["TMPDIR"] = folder.FullName
                }
            }), cancellationToken: token);

            async Task<JsonNode> Call(string name, JsonNode args)
            {
                var response = await client.CallToolAsync(name, args.Deserialize<Dictionary<string, object?>>()!,
                    cancellationToken: token);
                string body = Assert.Single(response.Content.OfType<TextContentBlock>()).Text!;
                Assert.False(response.IsError == true, body);
                return JsonNode.Parse(body)!;
            }

            var example = await Call("prepare_swiss_control_example",
                new JsonObject { ["splitHead"] = true, ["initialDeg"] = 37.5 });
            var assembly = example["assemblyArguments"]!.AsObject();
            var limits = new Dictionary<string, (double Min, double Max)>
            {
                ["X1"] = (-202, 0), ["Y1"] = (-286, 0), ["Z1"] = (-207, 0),
                ["X2"] = (-1, 265), ["Y2"] = (-15, 30.25), ["Z2"] = (-180, 1)
            };
            assembly["linearLimitsMm"] = JsonSerializer.SerializeToNode(limits.Select(pair =>
                new { role = pair.Key, min = pair.Value.Min, max = pair.Value.Max }));
            foreach (var axis in assembly["expectedAxes"]!.AsArray())
            {
                if (!limits.TryGetValue((string)axis!["role"]!, out var range)) continue;
                axis["min"] = range.Min;
                axis["max"] = range.Max;
            }

            assembly["generateCh"] = true;
            assembly["toolChangeMm"] = new JsonObject { ["x1"] = 0, ["z1"] = -100, ["z2"] = 0 };
            var result = await Call("assemble_swiss_osd_package", assembly);
            Assert.False(result.AsObject().ContainsKey("templateToolChangeOutsideLimits"));
            Assert.Equal(21, result["inventory"]!["files"]!.AsArray().Count);
            var hulls = result["generatedCh"]!.AsArray();
            Assert.Equal(10, hulls.Count);
            Assert.All(hulls, ch => Assert.Equal(1, (int)ch!["geometry"]!["mode"]!));
            Assert.Equal(640, hulls.Sum(ch => (int)ch!["geometry"]!["hulls"]!));
            Assert.True((bool)result["skeleton"]!["machineCoreVerified"]!);
            Assert.False((bool)result["machineCoreVerified"]!);
            Assert.True((bool)result["axisComparison"]!["matches"]!);
            Assert.Equal(9, (int)result["axisComparison"]!["actualCount"]!);
            var audit = await Call("audit_machine_files", result["headAuditArguments"]!);
            Assert.True((bool)audit["complete"]!);
            Assert.True((bool)audit["imageComparison"]!["matches"]!);
            Assert.Equal(10, (int)audit["linkCount"]!);
            Assert.True((bool)audit["xmlAxisComparison"]!["matches"]!);
            Assert.Equal(27, (int)audit["xmlAxisComparison"]!["comparedFields"]!);
            var heads = audit["swissHeads"]!.AsArray();
            Assert.Equal(new double[] { 0, 37.5, 90 }, heads.Select(h => (double)h!["angleDeg"]!));
            foreach (var head in heads)
                Assert.Equal(0.5, (double)head!["surfaceSeparation"]!["gapMm"]!, 8);

            var preview = example["previewArguments"]!;
            var pose = result["basePose"]!.DeepClone();
            pose["x1Mm"] = -202;
            pose["y1Mm"] = -286;
            preview["basePose"] = pose;
            var moved = await Call("preview_swiss_osd_package", preview);
            Assert.Equal(new double[] { -202, -286, 0 },
                moved["basePose"]!["offsetFromHomeMm"]!.Deserialize<double[]>());

            // A partial request must also restore Y2 without a Y2 image or expectedAxes.
            assembly.Remove("expectedAxes");
            assembly.Remove("nodeImages");
            assembly.Remove("spindleImages");
            assembly.Remove("generateCh");
            assembly.Remove("toolChangeMm");
            assembly["linearLimitsMm"] = JsonNode.Parse("""
                [{"role":"Y2","min":-15,"max":30.25},{"role":"Z2","min":-120.5,"max":20}]
                """);
            var partial = await Call("assemble_swiss_osd_package", assembly);
            Assert.Equal(new[] { "Z2" }, partial["templateToolChangeOutsideLimits"]!.Deserialize<string[]>());
            var y2 = partial["skeleton"]!["kinematicChains"]!["y2"]![1]!;
            Assert.Equal("Y2", (string?)y2["axis"]);
            Assert.Equal(30.25, (double)y2["joint"]!["max"]!);
            var report = await Call("audit_machine_files", partial["headAuditArguments"]!);
            Assert.Equal(2, (int)report["linkCount"]!);
            var axes = report["swissHeads"]![0]!["xmlAxisParameters"]!.AsArray()
                .ToDictionary(a => (string)a!["axis"]!);
            Check("Y2", -15, 30.25);
            Check("Z2", -120.5, 20);
            Check("X1", 0, 1000);

            void Check(string axis, double min, double max)
            {
                var row = axes[axis]!;
                Assert.Equal("ok", (string?)row["status"]);
                Assert.Equal(min, (double)row["min"]!);
                Assert.Equal(max, (double)row["max"]!);
                Assert.Equal(0, (double)row["initialValue"]!);
            }
        }
        finally { folder.Delete(true); }
    }
}
