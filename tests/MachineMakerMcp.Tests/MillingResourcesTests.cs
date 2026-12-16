using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class MillingResourcesTests
{
    [Fact]
    public void ReportsOnlyBuiltInLayoutsWithUniqueIds()
    {
        using var report = JsonDocument.Parse(MillingTools.CheckMillingResources());
        Assert.Equal("built-in", report.RootElement.GetProperty("source").GetString());
        var layouts = report.RootElement.GetProperty("layouts").EnumerateArray().ToArray();
        Assert.Equal(12, layouts.Length);
        Assert.Distinct(layouts.Select(item => item.GetProperty("id").GetString()));
        Assert.All(layouts, item =>
        {
            Assert.InRange(item.GetProperty("axes").GetInt32(), 3, 5);
            Assert.True(item.GetProperty("parts").GetInt32() > 0);
        });
    }

    [Fact]
    public void LegacyPoseOffsetMatchesTheBuiltInLayout()
    {
        var layout = MillingGeometryProfile.Find(MillingResources.Template);
        Assert.Equal(MillingResources.AxisZOffsetMm, layout.ToolClearance);
        Assert.Equal("AxisY", Assert.Single(layout.Parts, item => item.Id == "saddle_y").Owner);
    }

    [Fact]
    public void UnknownLayoutCannotSelectAnotherProfile()
    {
        var ex = Assert.Throws<McpException>(() => MillingGeometryProfile.Find(MillingResources.Template + "_other"));
        Assert.Equal(MillingGeometryProfile.LayoutError, ex.Message);
    }

    [Fact]
    public void ChangedDimensionsCannotModifyTheSharedGeometryProfile()
    {
        var layout = MillingGeometryProfile.Find(MillingResources.Template);
        var original = MillingGeometryProfile.ReadDimensions(null, layout);
        var edit = JsonSerializer.SerializeToElement(new { table = new { height = 125 } });
        var changed = MillingGeometryProfile.ReadDimensions(edit, layout);
        var saddle = Assert.Single(layout.Parts, part => part.Id == "saddle_y");
        Assert.Equal(-130d, MillingGeometryProfile.Height(saddle.Z, changed));
        Assert.Equal(original["table"]["height"], MillingGeometryProfile.ReadDimensions(null, layout)["table"]["height"]);
        using var duplicate = JsonDocument.Parse("""{"table":{"height":125,"height":126}}""");
        Assert.Throws<McpException>(() => MillingGeometryProfile.ReadDimensions(duplicate.RootElement, layout));
    }
}
