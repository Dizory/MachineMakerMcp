using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp.Tests;

[Collection(nameof(SwissNativeServer))]
public sealed class SwissNativeAcceptanceTests
{
    [SwissNativeFact]
    public Task AuditedSplitHeadMatchesCamLandmarksAndHandsOffTheControlPair() =>
        SwissNativeServer.Run(async Call =>
        {
            var prepared = await Call("prepare_swiss_control_example",
                new JsonObject { ["splitHead"] = true, ["acceptanceSetup"] = true });
            var assembly = await Call("assemble_swiss_osd_package", prepared["assemblyArguments"]!);
            Assert.True((bool)assembly["axisComparison"]!["matches"]!);
            Assert.Equal(9, (int)assembly["axisComparison"]!["actualCount"]!);
            Assert.False(assembly.AsObject().ContainsKey("controlChPairUnavailable"));

            var audit = await Call("audit_machine_files", assembly["headAuditArguments"]!);
            Assert.True((bool)audit["complete"]!);
            Assert.True((bool)audit["imageComparison"]!["matches"]!);
            Assert.Equal(10, (int)audit["imageComparison"]!["matchedCount"]!);
            Assert.True((bool)audit["xmlAxisComparison"]!["matches"]!);
            Assert.Equal(27, (int)audit["xmlAxisComparison"]!["comparedFields"]!);
            var links = audit["links"]!.AsArray().ToDictionary(link => (string)link!["parentId"]!);
            Assert.All(links.Values, link => Assert.True((bool)link!["ch"]!["matchesOsdSibling"]!));
            Assert.Equal("4666d716d631f3ce11bfe82b12a51311ed957d13286e7c36fabf05e585335a95",
                (string?)links["AxisX1"]!["osd"]!["sha256"]);
            Assert.Equal("00c89bbec620afd5a7412ddf79a2a606e0b1721e4599b670e3bceeb5c4a36c99",
                (string?)links["AxisB"]!["osd"]!["sha256"]);

            // Distances measured in three SprutCAM 20 simulation scene frames (mm).
            // Keep the labels in order. Swapping V and W would mask a reversed B rotation.
            Assert.Collection(audit["swissHeads"]!.AsArray(),
                pose => CheckPose(pose!, 0, 26.004807, 41.234088, 41.234088),
                pose => CheckPose(pose!, 45.25, 31.294391, 31.193271, 49.269461),
                pose => CheckPose(pose!, 90, 41.234088, 26.004807, 52.194348));

            var pair = await Call("check_ch_pair", assembly["controlChPairArguments"]!);
            Assert.Equal((string)audit["sourceSha256"]!, (string?)pair["sourceSha256"]);
            Assert.Equal("AxisX1", (string?)pair["firstBody"]!["nodeId"]);
            Assert.Equal("AxisY2", (string?)pair["secondBody"]!["nodeId"]);
            Assert.True((bool)pair["matches"]!);
            Assert.Equal("separated", (string?)pair["separation"]!["status"]);
            Assert.Equal("overlap", (string?)pair["overlap"]!["status"]);
            Assert.False((bool)pair["camVerified"]!);
            Assert.False((bool)pair["motionChecked"]!);
        });

    private static void CheckPose(JsonNode pose, double angle, double pu, double pv, double pw)
    {
        Assert.Equal(45.25, (double)pose["initialDeg"]!);
        Assert.Equal(0d, (double)pose["designDeg"]!);
        Assert.Equal(angle, (double)pose["angleDeg"]!);
        Assert.Equal(angle, (double)pose["effectiveDeg"]!);
        var axes = pose["xmlAxisParameters"]!.AsArray();
        Assert.Equal(9, axes.Count);
        Assert.All(axes, axis =>
        {
            Assert.Equal("ok", (string?)axis!["status"]);
            Assert.NotEqual(true, (bool?)axis["explicitlyDisabled"]);
        });

        // Local OSD vertices on the outside faces, before applying either pose matrix.
        var fixedPart = pose["fixedToX1"]!.Deserialize<double[]>()!;
        var rotating = pose["rotatingToX1"]!.Deserialize<double[]>()!;
        var p = Place(rotating, 10.25, 32, 0);
        const double toleranceMm = 1e-5;
        Assert.Equal(pu, Distance(p, Place(fixedPart, -10.25, 16, 0)), toleranceMm);
        Assert.Equal(pv, Distance(p, Place(fixedPart, -10.25, 0, 16)), toleranceMm);
        Assert.Equal(pw, Distance(p, Place(fixedPart, -10.25, 0, -16)), toleranceMm);
    }

    private static double[] Place(double[] matrix, double x, double y, double z)
    {
        double Row(int i) => matrix[i] * x + matrix[i + 1] * y + matrix[i + 2] * z + matrix[i + 3];
        return [Row(0), Row(4), Row(8)];
    }

    private static double Distance(double[] a, double[] b) =>
        Math.Sqrt(a.Zip(b, (x, y) => (x - y) * (x - y)).Sum());
}
