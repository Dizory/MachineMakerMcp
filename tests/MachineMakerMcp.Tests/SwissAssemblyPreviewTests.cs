using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp.Tests;

public sealed class SwissAssemblyPreviewTests
{
    [Fact]
    public async Task AssemblyHomePoseProjectsControlExampleIntoBase()
    {
        if (!OperatingSystem.IsWindows()) return;

        static SwissChainNode Linear(string name, double[] direction) =>
            new(Guid.NewGuid().ToString(), name, name, "Linear", null,
                new("mm", 0, 1000, true, 0, 0, 1, false, "Continues", direction));
        SwissChainNode[] path =
        [
            new(Guid.NewGuid().ToString(), "Base", null, "Unset", null, null),
            Linear("Y1", [0, 1, 0]),
            Linear("X1", [1, 0, 0])
        ];
        double[] home = [1, 0, 0, 13, 0, 1, 0, -27, 0, 0, 1, 41, 0, 0, 0, 1];
        var holders = new SwissNative.HolderReadback(0, 6,
            new(7, "X1", "X1TurnBlockNode", "ToolHolderNode", "Fixed", true),
            new(11, "B", "BTools1BlockNode", "ToolHolderNode", "Fixed", true));
        var unconfirmed = new SwissNative.ReadBack("19.0.0.5", true, true, holders,
            new SwissChains(path, [.. path], [], []), home);
        var confirmed = unconfirmed with { HomeCoreSha256 = EditorBuild.CoreEe2cac };

        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var existing = Directory.GetDirectories(temp, "MachineMakerSwissImages-*")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var example = JsonDocument.Parse(await OsdTools.PrepareSwissControlExample());
        var root = example.RootElement;
        string directory = Assert.IsType<string>(root.GetProperty("directory").GetString());
        Assert.True(Path.IsPathFullyQualified(directory), directory);
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        Assert.Equal(temp, Path.GetDirectoryName(directory), StringComparer.OrdinalIgnoreCase);
        Assert.StartsWith("MachineMakerSwissImages-", Path.GetFileName(directory), StringComparison.Ordinal);
        Assert.DoesNotContain(directory, existing);
        try
        {
            var spec = SwissAxisComparison.Parse(root.GetProperty("assemblyArguments").GetProperty("expectedAxes"));
            var skeleton = new JsonObject();
            var response = new JsonObject { ["skeleton"] = skeleton };
            OsdTools.AddSwissHomePose(response, unconfirmed, spec);
            Assert.Single(response);
            Assert.Empty(skeleton);

            OsdTools.AddSwissHomePose(response, confirmed, null);
            Assert.Single(response);
            Assert.Single(skeleton);
            Assert.Equal(home, skeleton["x1ToBaseAtHome"]!.Deserialize<double[]>()!);

            response = new JsonObject { ["skeleton"] = new JsonObject() };
            OsdTools.AddSwissHomePose(response, confirmed, spec);
            using var input = JsonDocument.Parse(Assert.IsType<JsonObject>(response["basePose"]).ToJsonString());
            var args = root.GetProperty("previewArguments");
            using var preview = JsonDocument.Parse(await OsdTools.PreviewSwissOsdPackage(
                args.GetProperty("path").GetString()!, args.GetProperty("manifestSha256").GetString()!,
                args.GetProperty("setup"), args.GetProperty("assemblyToX1"), args.GetProperty("bindings"),
                basePose: input.RootElement));

            var pose = preview.RootElement.GetProperty("basePose");
            Assert.Equal("Base", pose.GetProperty("frame").GetString());
            Assert.Equal(home, pose.GetProperty("x1ToBase").Deserialize<double[]>()!);
            var placements = pose.GetProperty("placements");
            Assert.Equal(4, placements.GetArrayLength());
            var inX1 = preview.RootElement.GetProperty("placements").EnumerateArray()
                .ToDictionary(item => item.GetProperty("nodeId").GetString()!);
            foreach (var item in placements.EnumerateArray())
            {
                string id = item.GetProperty("nodeId").GetString()!;
                Assert.True(inX1.Remove(id, out var local), id);
                var baseMatrix = item.GetProperty("matrixRowMajor");
                var localMatrix = local.GetProperty("matrixRowMajor");
                foreach (int index in new[] { 3, 7, 11 })
                    Assert.Equal(localMatrix[index].GetDouble() + home[index], baseMatrix[index].GetDouble(), precision: 8);
            }
            Assert.Empty(inX1);
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*.osd")) File.Delete(file);
            File.Delete(Path.Combine(directory, "assembly.mm.json"));
            Directory.Delete(directory);
        }
    }
}
