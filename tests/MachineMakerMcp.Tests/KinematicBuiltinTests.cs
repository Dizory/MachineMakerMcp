using System.Text.Json;

namespace MachineMakerMcp.Tests;

public class KinematicBuiltinTests
{
    [Fact]
    public void CatalogDefinitionsSupportOfflinePreview()
    {
        using var catalog = JsonDocument.Parse(OsdTools.InspectStandardTemplate());
        var builtin = catalog.RootElement.GetProperty("builtin");
        var lathe = builtin.GetProperty("latheLayouts").EnumerateArray().ToArray();
        var swiss = builtin.GetProperty("swissLayouts").EnumerateArray().ToArray();
        Assert.Equal(7, lathe.Length);
        Assert.Equal(5, swiss.Length);

        foreach (var entry in lathe.Concat(swiss))
        {
            string id = entry.GetString()!;
            using var inspected = JsonDocument.Parse(OsdTools.InspectStandardTemplate(id));
            var definition = inspected.RootElement.GetProperty("definition");
            Assert.False(inspected.RootElement.TryGetProperty("template", out _));
            if (id.StartsWith("Swiss/", StringComparison.Ordinal))
            {
                Assert.Equal(id["Swiss/".Length..], definition.GetProperty("swiss").GetProperty("layout").GetString());
                Assert.Equal("synthetic", inspected.RootElement.GetProperty("source").GetString());
            }

            using var preview = JsonDocument.Parse(OsdTools.PreviewMachineKinematics(definition));
            Assert.Equal(JsonValueKind.Object, preview.RootElement.ValueKind);
        }
    }
}
