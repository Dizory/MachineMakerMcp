using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class FixedTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-fixed-");
    private readonly string path;
    private readonly JsonElement layout;
    private readonly JsonElement poses;
    private readonly JsonElement world;

    public FixedTests()
    {
        path = Path.Combine(folder.FullName, "test.mm.json");
        File.WriteAllText(path, """
            {"schema":"mm.assembly/1","units":"mm","nodes":[
                {"id":"","parent":null,"name":"part","model":"part.osd"},
                {"id":"/Items/1","parent":"","name":"part","model":"part.osd"},
                {"id":"/Items/2","parent":"","name":"part","model":"part.osd"}],
             "models":[{"path":"part.osd","sha256":null,"ch":"not_requested"}],"diagnostics":[]}
            """);
        layout = JsonSerializer.Deserialize<JsonElement>("""
            {"nodes":[{"id":"Z","parent":"Base"},{"id":"X","parent":"Y"},
                      {"id":"Y","parent":"Base"},{"id":"Base","parent":null}],
             "bindings":[{"nodeId":"/Items/1","target":"Z"},{"nodeId":"/Items/2","target":"X"},
                         {"nodeId":"","target":"Z"}]}
            """);
        var placements = new[] { "/Items/2", "/Items/1", "" }.Select((nodeId, i) => new
        {
            nodeId, matrixRowMajor = new double[] { 1,0,0,0, 0,1,0,0, 0,0,1,i+1, 0,0,0,1 }
        }).ToArray();
        poses = JsonSerializer.SerializeToElement(new { units = "mm", placements });
        world = JsonSerializer.SerializeToElement(new { units = "mm", frame = "Base", placements });
    }

    private Task<string> Check(string[]? ids = null, string[]? empty = null) =>
        AssemblyTools.CheckMillingExport(path, layout, poses, default, empty, ids);

    [Fact]
    public async Task EmptyOptionKeepsOriginalReportAndGuard()
    {
        string original = await Check();
        Assert.Equal(original, await Check([]));
        Assert.DoesNotContain("fixedId", original);
        Assert.Contains("TARGET_REUSED", original);
        Assert.Equal("TARGET_REUSED", (await Assert.ThrowsAsync<McpException>(() =>
            AssemblyTools.LocalizeMillingPoses(path, layout, world, default, []))).Message);
    }

    [Fact]
    public async Task KeepsManifestOrderAndAllowsRootAsFixedOccurrence()
    {
        string reply = await Check(["/Items/1", ""]);
        Assert.Equal(reply, await Check(["", "/Items/1"]));
        var result = JsonSerializer.Deserialize<JsonElement>(reply);
        Assert.False(result.GetProperty("inputsAccepted").GetBoolean());
        Assert.Equal("MODEL_UNAVAILABLE", Assert.Single(result.GetProperty("blockers").EnumerateArray()).GetString());
        var rows = result.GetProperty("assignments");
        Assert.Equal("ZPartE3B0C44298FC1C14", rows[0].GetProperty("fixedId").GetString());
        Assert.Equal("Images/ZPart129E9A0A9CFE657C.osd", rows[1].GetProperty("image").GetString());
        Assert.Equal("Z", rows[1].GetProperty("target").GetString());
        Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("fixedId").ValueKind);
        var localized = JsonSerializer.Deserialize<JsonElement>(
            await AssemblyTools.LocalizeMillingPoses(path, layout, world, default, ["/Items/1"]));
        var placements = localized.GetProperty("poses").GetProperty("placements");
        Assert.Equal(new[] { -397, -398, 1 },
            placements.EnumerateArray().Select(p => p.GetProperty("matrixRowMajor")[11].GetInt32()));
    }

    [Fact]
    public async Task InvalidSelectionsNeverAuthorizeAnEmptyChild()
    {
        foreach (var ids in new string[][] { [null!], ["/Items/9"], ["", ""] })
            Assert.Equal("FIXED_NODE", (await Assert.ThrowsAsync<McpException>(() => Check(ids))).Message);
        Assert.Equal("FIXED_TARGET", (await Assert.ThrowsAsync<McpException>(() => Check(["/Items/2"]))).Message);
        Assert.Equal("EMPTY_AXIS_TARGET", (await Assert.ThrowsAsync<McpException>(() =>
            Check(["", "/Items/1"], ["Z"]))).Message);
    }

    public void Dispose() => folder.Delete(true);
}
