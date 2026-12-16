using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class MillingGeometryProfile
{
    internal const string LayoutError = "MILLING_GEOMETRY_LAYOUT";
    internal const string DimensionsError = "MILLING_GEOMETRY_DIMENSIONS";

    internal sealed record Part(string Id, string Owner, string Frame, double[] Size,
        double X, double Y, string Z, bool Top = false, bool Cylinder = false, double RotationZ = 0)
    {
        internal string[] Dimensions => Cylinder ? ["diameter", "length"] : ["width", "length", "height"];
    }

    internal sealed record Layout(string Name, double ToolClearance, Part[] Parts)
    {
        internal string Id => "MillMachine_" + Name;
    }

    // IDs and nominal dimensions match the existing API. The contours are
    // generated locally from the corresponding bounding solids.
    private static readonly Layout[] Layouts =
    [
        new("3d_Z_Tool_YX_Workpiece", 400,
        [
            new("table", "Workpiece", "Workpiece", [400, 1000, 60], 0, -50, "0", Top: true),
            new("spindle", "Tool", "Tool", [120, 90, 0], 0, 0, "0", Cylinder: true),
            new("head", "Tool", "Tool", [440, 280, 240], 0, 100, "spindle.length"),
            new("saddle_y", "AxisY", "Workpiece", [440, 680, 90], 0, -50, "-table.height-5", Top: true),
            new("base", "Base", "Base", [1200, 1400, 300], 0, 180, "-table.height-saddle_y.height-10", Top: true),
            new("column", "Base", "Base", [340, 460, 1100], 0, 500, "-table.height-saddle_y.height-10"),
        ]),
        new("3d_XYZ_Tool", 400,
        [
            new("table", "Workpiece", "Workpiece", [400, 1000, 60], 0, -50, "0", Top: true),
            new("spindle", "Tool", "Tool", [120, 90, 0], 0, 0, "0", Cylinder: true),
            new("head", "Tool", "Tool", [260, 240, 300], 0, 0, "spindle.length"),
            new("base", "Base", "Base", [1600, 1500, 300], 0, 0, "-table.height-5", Top: true),
            new("left_column", "Base", "Base", [180, 1400, 1065], 0, -650, "-65"),
            new("right_column", "Base", "Base", [180, 1400, 1065], 0, 650, "-65"),
            new("crossbeam", "AxisX", "AxisX", [1480, 220, 180], -225, 0, "600"),
            new("saddle_y", "AxisY", "AxisY", [260, 200, 360], -225, 0, "230"),
        ]),
        new("3d_YZ_Tool_X_Workpiece", 400,
        [
            new("table", "Workpiece", "Workpiece", [400, 1000, 60], 0, -50, "0", Top: true),
            new("spindle", "Tool", "Tool", [120, 90, 0], 0, 0, "0", Cylinder: true),
            new("head", "Tool", "Tool", [380, 280, 240], 0, 100, "spindle.length"),
            new("base", "Base", "Base", [1200, 1400, 300], 0, 180, "-table.height-5", Top: true),
            new("column", "AxisY", "AxisY", [340, 460, 1100], 0, 470, "-400-table.height-5"),
        ]),
        new("3d_Y_Tool_ZX_Workpiece", 400,
        [
            new("table", "Workpiece", "Workpiece", [400, 1000, 60], 0, -50, "0", Top: true),
            new("spindle", "Tool", "Tool", [120, 90, 0], 0, 0, "0", Cylinder: true),
            new("head", "Tool", "Tool", [380, 280, 240], 0, 100, "spindle.length"),
            new("base", "Base", "Base", [1200, 1400, 300], 0, 180, "-410", Top: true),
            new("column", "Base", "Base", [340, 460, 1140], 0, 520, "-410"),
            new("saddle_y", "AxisY", "Tool", [800, 300, 160], 0, 300, "spindle.length+head.height+5"),
            new("knee_z", "AxisZ", "Workpiece", [590, 680, 220], 0, -50, "-table.height-5", Top: true),
        ]),
        new("4d_ZY_Tool_XB_Workpiece", 150,
        [
            new("base", "Base", "Base", [1300, 1300, 300], 0, 100, "-500", Top: true),
            new("saddle_x", "AxisX", "AxisX", [750, 900, 70], 0, -50, "-495"),
            new("b_bracket", "AxisX", "AxisX", [160, 320, 400], 0, 305, "-420"),
            new("b_housing", "AxisX", "AxisB", [200, 160, 0], 0, 0, "60", Cylinder: true),
            new("table", "Workpiece", "Workpiece", [400, 400, 50], 0, 0, "0", Top: true),
            new("b_arm_plate", "Workpiece", "Workpiece", [500, 400, 35], 0, 50, "-table.height-35"),
            new("b_arm_riser", "Workpiece", "Workpiece", [50, 300, 255], 0, 280, "-table.height"),
            new("column", "Base", "Base", [300, 480, 1450], 0, 600, "-500"),
            new("spindle", "Tool", "Tool", [120, 90, 0], 0, 0, "0", Cylinder: true),
            new("head", "Tool", "Tool", [400, 300, 230], 0, 50, "spindle.length"),
            new("slide_z", "AxisZ", "Tool", [700, 500, 180], 0, 100, "spindle.length+head.height+5"),
        ]),
        new("4d_XY_Tool_ZB_Workpiece", 400,
        [
            new("base", "Base", "Base", [2400, 1400, 300], 0, -100, "-805", Top: true),
            new("left_column", "Base", "Base", [300, 1100, 1600], 0, -950, "-805"),
            new("right_column", "Base", "Base", [200, 1100, 1600], 0, 850, "-805"),
            new("crossbeam", "AxisX", "AxisX", [1800, 300, 180], 0, 0, "395"),
            new("spindle", "Tool", "Tool", [120, 90, 0], 0, 0, "0", Cylinder: true),
            new("head", "Tool", "Tool", [260, 260, 300], 0, 0, "spindle.length"),
            new("knee_z", "AxisZ", "AxisZ", [140, 480, 400], -250, -725, "-500"),
            new("b_housing", "AxisZ", "AxisB", [240, 145, 0], 0, 0, "-150", Cylinder: true),
            new("table", "Workpiece", "Workpiece", [400, 400, 50], 0, 150, "0", Top: true),
            new("b_arm_plate", "Workpiece", "Workpiece", [440, 320, 180], 0, 130, "-table.height-80"),
        ]),
        new("5d_Head_Head", 550,
        [
            new("table", "Workpiece", "Workpiece", [400, 900, 60], 0, 0, "0", Top: true),
            new("base", "Base", "Base", [1400, 2000, 300], 0, 200, "-215", Top: true),
            new("left_column", "Base", "Base", [1100, 180, 1415], -800, 300, "-215"),
            new("right_column", "Base", "Base", [1100, 180, 1415], 800, 300, "-215"),
            new("crossbeam", "AxisY", "AxisY", [240, 1780, 200], 0, 350, "650"),
            new("saddle_x", "AxisX", "AxisX", [240, 350, 295], 0, 235, "350"),
            new("slide_z", "AxisZ", "AxisZ", [220, 260, 500], 0, 0, "75"),
            new("c_head", "AxisC", "AxisC", [240, 70, 0], 0, 0, "0", Cylinder: true),
            new("a_fork", "AxisC", "AxisC", [200, 360, 200], 0, 0, "-200"),
            new("spindle", "Tool", "Tool", [120, 60, 0], 0, 0, "0", Cylinder: true),
            new("head", "Tool", "Tool", [180, 200, 100], 0, 0, "spindle.length"),
        ]),
        new("5d_Head_Table_ZB_Tool", 650,
        [
            new("base", "Base", "Base", [1600, 1300, 300], 0, 200, "-175", Top: true),
            new("saddle_x", "AxisX", "AxisX", [600, 900, 60], 0, 0, "-170"),
            new("saddle_y", "AxisY", "AxisY", [500, 500, 100], 0, 0, "-105"),
            new("table", "Workpiece", "AxisC", [400, 150, 0], 0, 0, "0", Cylinder: true),
            new("column", "Base", "Base", [320, 500, 1300], 0, 790, "-175"),
            new("slide_z", "AxisZ", "AxisZ", [130, 400, 500], 0, 560, "-250"),
            new("b_housing", "AxisZ", "AxisB", [200, 150, 0], 0, 0, "-240", Cylinder: true),
            new("spindle", "Tool", "Tool", [120, 70, 0], 0, 0, "0", Cylinder: true),
            new("head", "Tool", "Tool", [160, 200, 230], 0, 0, "spindle.length"),
        ]),
        new("5d_Head_Table_XZB_Tool", 600,
        [
            new("base", "Base", "Base", [1500, 1400, 300], 0, 150, "-150", Top: true),
            new("saddle_y", "AxisY", "AxisY", [650, 750, 140], 0, 0, "-145"),
            new("table", "Workpiece", "AxisC", [400, 100, 0], 0, 0, "0", Cylinder: true),
            new("column", "AxisX", "AxisX", [300, 500, 1300], 0, 560, "-750"),
            new("slide_z", "AxisZ", "AxisZ", [610, 260, 250], 0, 100, "285"),
            new("b_housing", "AxisZ", "AxisB", [260, 160, 0], 0, 0, "105", Cylinder: true),
            new("spindle", "Tool", "Tool", [120, 70, 0], 0, 0, "0", Cylinder: true),
            new("head", "Tool", "AxisB", [420, 100, 0], 0, 0, "0", Cylinder: true),
        ]),
        new("5d_Table_Table_YZ_Tool", 0,
        [
            new("base", "Base", "Base", [1700, 1400, 300], 0, 220, "-850", Top: true),
            new("saddle_x", "AxisX", "AxisX", [1000, 1100, 60], 0, 0, "-845"),
            new("trunnion_left", "AxisX", "Base", [140, 320, 380], 0, -415, "-780"),
            new("trunnion_right", "AxisX", "Base", [140, 320, 380], 0, 415, "-780"),
            new("cradle", "AxisB", "Base", [400, 680, 210], 0, 0, "-640", RotationZ: -90),
            new("table", "Workpiece", "AxisC", [400, 150, 0], 0, 0, "0", Cylinder: true),
            new("column", "Base", "Base", [300, 400, 1550], -250, 800, "-850"),
            new("saddle_y", "AxisY", "AxisY", [1000, 230, 180], -250, 350, "705"),
            new("spindle", "Tool", "Tool", [120, 90, 0], 0, 0, "0", Cylinder: true),
            new("head", "Tool", "Tool", [220, 260, 600], 0, 0, "spindle.length"),
        ]),
        new("5d_Table_Table_XYZ_Tool", 0,
        [
            new("base", "Base", "Base", [1600, 1500, 300], 0, 0, "-850", Top: true),
            new("trunnion_front", "Base", "Base", [320, 140, 450], -415, 0, "-850"),
            new("trunnion_back", "Base", "Base", [320, 140, 450], 415, 0, "-850"),
            new("cradle", "AxisB", "Base", [400, 680, 210], 0, 0, "-640"),
            new("table", "Workpiece", "AxisC", [400, 150, 0], 0, 0, "0", Cylinder: true),
            new("spindle", "Tool", "Tool", [120, 90, 0], 0, 0, "0", Cylinder: true),
            new("head", "Tool", "Tool", [260, 240, 300], 0, 0, "spindle.length"),
            new("left_column", "Base", "Base", [180, 1400, 1450], 0, -650, "-850"),
            new("right_column", "Base", "Base", [180, 1400, 1450], 0, 650, "-850"),
            new("crossbeam", "AxisX", "AxisX", [1480, 220, 180], -225, 0, "600"),
            new("saddle_y", "AxisY", "AxisY", [260, 200, 360], -225, 0, "230"),
        ]),
        new("5d_Table_Table_XZ_Tool", 0,
        [
            new("base", "Base", "Base", [1500, 1600, 300], 0, 150, "-850", Top: true),
            new("saddle_y", "AxisY", "AxisY", [1000, 1100, 60], 0, 0, "-845"),
            new("trunnion_front", "AxisY", "Base", [320, 140, 380], -415, 0, "-780"),
            new("trunnion_back", "AxisY", "Base", [320, 140, 380], 415, 0, "-780"),
            new("cradle", "AxisB", "Base", [400, 680, 210], 0, 0, "-640"),
            new("table", "Workpiece", "AxisC", [400, 150, 0], 0, 0, "0", Cylinder: true),
            new("left_column", "Base", "Base", [240, 200, 1450], -650, 450, "-850"),
            new("right_column", "Base", "Base", [240, 200, 1450], 650, 450, "-850"),
            new("crossbeam", "Base", "Base", [220, 1500, 180], 0, 450, "600"),
            new("saddle_x", "AxisX", "AxisX", [240, 340, 295], 0, 215, "300"),
            new("spindle", "Tool", "Tool", [120, 90, 0], 0, 0, "0", Cylinder: true),
            new("head", "Tool", "Tool", [180, 260, 460], 0, 0, "spindle.length"),
        ]),
    ];

    internal static IReadOnlyList<Layout> Catalog => Layouts;

    internal static Layout Find(string id) =>
        Layouts.SingleOrDefault(layout => layout.Id == id) ?? throw new McpException(LayoutError);

    internal static Dictionary<string, Dictionary<string, double>> ReadDimensions(JsonElement? input, Layout layout)
    {
        var parts = layout.Parts.ToDictionary(part => part.Id, StringComparer.Ordinal);
        var overrides = new Dictionary<string, Dictionary<string, double>>(StringComparer.Ordinal);
        if (input is { } root)
        {
            if (root.ValueKind != JsonValueKind.Object) throw new McpException(DimensionsError);
            foreach (var value in root.EnumerateObject())
            {
                if (!parts.TryGetValue(value.Name, out var part) ||
                    value.Value.ValueKind != JsonValueKind.Object || !overrides.TryAdd(value.Name, new(StringComparer.Ordinal)))
                    throw DimensionError(value.Name);
                var supplied = overrides[value.Name];
                foreach (var dimension in value.Value.EnumerateObject())
                    if (!part.Dimensions.Contains(dimension.Name, StringComparer.Ordinal) ||
                        dimension.Value.ValueKind != JsonValueKind.Number ||
                        !dimension.Value.TryGetDouble(out double size) || !(size is >= 1 and <= 100_000) ||
                        !supplied.TryAdd(dimension.Name, size))
                        throw DimensionError(value.Name);
                if (supplied.Count == 0) throw DimensionError(value.Name);
            }
        }

        return layout.Parts.ToDictionary(part => part.Id, part =>
        {
            var supplied = overrides.GetValueOrDefault(part.Id);
            return part.Dimensions.Select((key, index) => (Key: key, Size: supplied?.GetValueOrDefault(key, part.Size[index]) ?? part.Size[index]))
                .ToDictionary(item => item.Key, item => item.Size, StringComparer.Ordinal);
        }, StringComparer.Ordinal);
    }

    internal static double Height(string expression, IReadOnlyDictionary<string, Dictionary<string, double>> dimensions)
    {
        // The profiles use sums of offsets and dimension references along Z.
        double height = 0;
        foreach (Match term in HeightTerms().Matches(expression))
        {
            string key = term.Groups["value"].Value;
            double size;
            if (key.IndexOf('.') is int separator && separator >= 0)
                size = dimensions[key[..separator]][key[(separator + 1)..]];
            else
                size = double.Parse(key, CultureInfo.InvariantCulture);
            height += term.Groups["sign"].Value == "-" ? -size : size;
        }
        return height;
    }

    private static McpException DimensionError(string id) =>
        new(id.Length <= 48 && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_')
            ? $"{DimensionsError}: {id}" : DimensionsError);

    [GeneratedRegex(@"\G(?<sign>[+-]?)(?<value>[a-z][a-z0-9_]*\.[a-z]+|[0-9]+)", RegexOptions.CultureInvariant)]
    private static partial Regex HeightTerms();
}
