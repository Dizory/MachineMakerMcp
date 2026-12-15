using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissHolderSnapInputTests
{
    private const string Pick = """{"nodeId":"/Items/3","index":0}""";

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"lathe7":null,"axial11":null}""")]
    [InlineData("""{"lathe7":{"nodeId":"x"},"axial11":""" + Pick + "}")]
    [InlineData("""{"lathe7":{"nodeId":"x","index":0,"index":1},"axial11":""" + Pick + "}")]
    [InlineData("""{"lathe7":{"nodeId":"x","index":"0"},"axial11":""" + Pick + "}")]
    [InlineData("""{"lathe7":{"nodeId":" ","index":1},"axial11":""" + Pick + "}")]
    [InlineData("""{"lathe7":{"nodeId":"x","index":0,"branch":"fixed"},"axial11":""" + Pick + "}")]
    public async Task RejectsAmbiguousOrIncompleteSelectionBeforeReadingPackage(string raw)
    {
        var selection = JsonSerializer.Deserialize<JsonElement>(raw);
        await Reject(selection, JsonSerializer.SerializeToElement(new { }), "SWISS_HOLDER_SNAP_FORMAT");
    }

    [Fact]
    public async Task RejectsTwoSourcesForHolderPositions()
    {
        var selection = JsonSerializer.SerializeToElement(new
        {
            lathe7 = new { nodeId = "/Items/3", index = 0 },
            axial11 = new { nodeId = "/Items/2", index = 0 }
        });
        var setup = JsonSerializer.SerializeToElement(new
        {
            initialDeg = 45, designDeg = 0, centerInX1Mm = new[] { 0, 0, 0 }, thicknessMm = 10,
            holderPositionsMm = new { lathe7 = new[] { 1, 2, 3 }, axial11 = new[] { 1, 2, 3 } }
        });
        await Reject(selection, setup, "SWISS_HOLDER_SNAP_CONFLICT");
    }

    private static async Task Reject(JsonElement selection, JsonElement setup, string code)
    {
        var error = await Assert.ThrowsAsync<McpException>(() =>
            OsdTools.PreviewSwissOsdPackage("", "", setup, default, default, holderSnaps: selection));
        Assert.Equal(code, error.Message);
    }
}
