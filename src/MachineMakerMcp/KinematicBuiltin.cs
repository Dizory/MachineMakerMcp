using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicBuiltin
{
    internal static readonly string[] SwissLayouts = ["A", "B", "C", "D", "JSL"];

    internal static object Catalog() => new
    {
        latheLayouts = KinematicLatheLayouts.BuiltinIds,
        swissLayouts = SwissLayouts.Select(layout => "Swiss/" + layout).ToArray(),
        syntheticSwissDimensions = true
    };

    internal static object Inspect(string id)
    {
        if (KinematicLatheLayouts.BuiltinIds.Contains(id, StringComparer.Ordinal))
            return KinematicLatheLayouts.Generate(id, null);

        const string prefix = "Swiss/";
        if (!id.StartsWith(prefix, StringComparison.Ordinal) ||
            !SwissLayouts.Contains(id[prefix.Length..], StringComparer.Ordinal))
            throw new McpException("KINEMATIC_STANDARD_ID");

        string layout = id[prefix.Length..];
        var axes = new Dictionary<string, object>
        {
            ["X1"] = new { min = -40, max = 40 },
            ["Y1"] = new { min = -30, max = 30 },
            ["Z1"] = new { min = -100, max = 100 },
            ["C1"] = new { min = -360, max = 360 },
            ["X2"] = new { min = -40, max = 40 },
            ["Z2"] = new { min = -100, max = 100 },
            ["C2"] = new { min = -360, max = 360 }
        };
        if (layout is "C" or "D")
            axes.Add("Y2", new { min = -30, max = 30 });

        var definition = new
        {
            name = $"Swiss {layout} (generic)",
            swiss = new
            {
                layout, maxD = 20, maxZ = 100, thickness = 8, axes,
                tools = new[] { new { group = "LatheTools", slot = 1, number = 1, origin = new[] { 0, 0, 0 } } }
            },
            toolChange = new { positions = new Dictionary<string, int> { ["X1"] = 0, ["Z1"] = 0, ["Z2"] = 0 }, mode = "DoNotUse" }
        };

        return new
        {
            schema = "mm.builtin-kinematic-definition/1",
            id,
            definition,
            source = "synthetic",
            runtimeBaseType = "SwissLathe2ChannelTemplate",
            notes = new[]
            {
                "Пример без B, с Y2 в C и D. Размеры, ходы и положение инструмента условные.",
                "MCP готовит definition и черновик автономно. Целевая среда должна поддерживать SwissLathe2ChannelTemplate."
            }
        };
    }

    internal static bool IsId(string id) =>
        id.StartsWith("Swiss/", StringComparison.Ordinal) ||
        KinematicLatheLayouts.BuiltinIds.Contains(id, StringComparer.Ordinal);
}

internal static partial class KinematicLatheLayouts
{
    internal static IEnumerable<string> BuiltinIds => Layouts.Select(layout => layout.Id);
}
