using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class MillingGeometryProfile
{
    private static readonly Dictionary<string, string> Layouts = new(StringComparer.Ordinal)
    {
        ["MillMachine_3d_Z_Tool_YX_Workpiece"] = "946c9a2ee57312ee226b64e0552321fdcd25d3590bcee10485456d71c7d92f7e",
        ["MillMachine_3d_XYZ_Tool"] = "90cbe3beea59b3206e8527c5a75d22d1112f168959c4779093c9993bfc20b65a",
        ["MillMachine_3d_YZ_Tool_X_Workpiece"] = "e073845d1c8a21cec32fbaadc2493f629213ea867c7433855712a1d5b686ecb3",
        ["MillMachine_3d_Y_Tool_ZX_Workpiece"] = "479fffe039cf61afc6ba250561203126e703050f6a3002d1fe8f9c1d201970e3",
        ["MillMachine_4d_ZY_Tool_XB_Workpiece"] = "0c4f9ca33097e593a4d66bb75ed9aab00d0b7b3e47f1123b24bfcb9783b5fad2",
        ["MillMachine_4d_XY_Tool_ZB_Workpiece"] = "7fd38b3285bb988cfc25ba919464d7f6968691604c99260bccca8ca9574ab17a",
        ["MillMachine_5d_Head_Head"] = "b888b1666db0d9e5fb5e1111a96cdd3c948ccba259838b99bf871aa8c11a5603",
        ["MillMachine_5d_Head_Table_ZB_Tool"] = "c905562c71e7784e804370ac6ee74735ab307293b0c9bbf556a6e759ad7f7b06",
        ["MillMachine_5d_Head_Table_XZB_Tool"] = "4bb9166f4bdb39a0084e5e9d622ae5af5a7686a716491fb291b2b4e5b97b925e",
        ["MillMachine_5d_Table_Table_YZ_Tool"] = "5e55178d4565b6bddccb6e7b1b999f9d3fed9f49e8837958f32f546f7ffaeb72",
        ["MillMachine_5d_Table_Table_XYZ_Tool"] = "1e6bd3ea7695816bd9fe7b6784cf633c7e4ef537b29e094a71652d39a66055be",
        ["MillMachine_5d_Table_Table_XZ_Tool"] = "dc99df6df493df9dd8fbd359867f52f920869ed2e29d22e59a1dc4a0189c6194"
    };

    internal const string LayoutError = "MILLING_GEOMETRY_LAYOUT";
    internal const string DimensionsError = "MILLING_GEOMETRY_DIMENSIONS";
    internal const string ResourceError = "MILLING_GEOMETRY_RESOURCES";
    internal const int MaxParts = 32;

    internal sealed record Part(string Id, bool Cylinder)
    {
        internal string[] Dimensions => Cylinder ? ["diameter", "length"] : ["width", "length", "height"];
    }

    internal static Dictionary<string, string> Pins(string layout)
    {
        if (layout == null || !Layouts.TryGetValue(layout, out string? pin) || !KinematicStandard.IsMillingLayout(layout))
            throw new McpException(LayoutError);
        return new(StringComparer.Ordinal)
        {
            [layout] = pin,
            ["Shapes"] = "04234c5c2769b8e7b2fc560e2f486e577fcf2c50be0bef22d1ec378a5a2bfc9f",
            ["MillingMachineExtensions"] = MillingResources.ExtensionsHash
        };
    }

    internal static Dictionary<string, Part> ReadParts(string text, string layout)
    {
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (root.GetProperty("version").GetInt32() != 1 || root.GetProperty("id").GetString() != layout ||
            root.GetProperty("parts") is not { ValueKind: JsonValueKind.Array } parts ||
            parts.GetArrayLength() is < 1 or > MaxParts)
            throw new InvalidDataException(ResourceError);
        var result = new Dictionary<string, Part>(StringComparer.Ordinal);
        foreach (var item in parts.EnumerateArray())
        {
            string? id = item.GetProperty("id").GetString();
            if (id == null || !PartId().IsMatch(id) ||
                !result.TryAdd(id, new(id, item.GetProperty("cylinder").GetBoolean())))
                throw new InvalidDataException(ResourceError);
        }
        return result;
    }

    internal static Dictionary<string, Dictionary<string, double>> ReadDimensions(JsonElement? input,
        IReadOnlyDictionary<string, Part>? catalog = null)
    {
        var result = new Dictionary<string, Dictionary<string, double>>(StringComparer.Ordinal);
        if (input is null) return result;
        var root = input.Value;
        if (root.ValueKind != JsonValueKind.Object) throw new McpException(DimensionsError);
        foreach (var part in root.EnumerateObject())
        {
            if (result.Count >= MaxParts || !PartId().IsMatch(part.Name) ||
                part.Value.ValueKind != JsonValueKind.Object ||
                !result.TryAdd(part.Name, new(StringComparer.Ordinal)))
                throw new McpException(DimensionsError);
            string[] keys = ["diameter", "width", "length", "height"];
            if (catalog != null)
            {
                if (!catalog.TryGetValue(part.Name, out var item))
                    throw new McpException($"{DimensionsError}: {part.Name}");
                keys = item.Dimensions;
            }
            var dimensions = result[part.Name];
            foreach (var dimension in part.Value.EnumerateObject())
            {
                if (!keys.Contains(dimension.Name, StringComparer.Ordinal) ||
                    dimension.Value.ValueKind != JsonValueKind.Number ||
                    !dimension.Value.TryGetDouble(out double value) || !ValidDimension(value) ||
                    !dimensions.TryAdd(dimension.Name, value))
                    throw new McpException($"{DimensionsError}: {part.Name}");
            }
            if (dimensions.Count == 0) throw new McpException($"{DimensionsError}: {part.Name}");
        }
        return result;
    }

    internal static bool ValidDimension(double value) => value is >= 1 and <= 100_000;

    internal static bool IsPartId(string? value) => value != null && PartId().IsMatch(value);

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,47}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PartId();
}
