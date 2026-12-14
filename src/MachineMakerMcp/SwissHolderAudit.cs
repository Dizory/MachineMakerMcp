using System.Globalization;
using System.Xml.Linq;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    // Recognize only the two explicit Tool1 groups emitted by the Type A pair writer.
    // These are dimensions in the file. They do not establish which blocks CAM activates.
    private static SwissTools.HolderPositions? ReadSwissHolders(XElement dimensions, XElement x1, XElement b)
    {
        if (!HasHolderBlock(x1, "ODTools", "ODTurnToolsBlock", "ODTurnTools") ||
            !HasHolderBlock(b, "AxialBlock", "AxialBlockNode", "MainAxialTools") ||
            !TryReadToolPoint(dimensions, "LatheTools", "7", out var lathe) ||
            !TryReadToolPoint(dimensions, "AxialTools", "11", out var axial))
            return null;

        // Inverse of SwissOutput.VerifyTool. CalculateManualB expects local block coordinates.
        return new([-lathe.Y, -lathe.Z, lathe.X], [-axial.Y, -axial.X, -axial.Z]);
    }

    private static XElement? HolderChild(XElement parent, string name) =>
        parent.Elements().Where(e => e.Name.LocalName == name || (string?)e.Attribute("ID") == name)
            .Take(2).ToArray() is [var child] && child.Name == name && child.Attribute("ID") is null
            ? child : null;

    private static bool HasHolderBlock(XElement axis, string group, string block, string leaf)
    {
        var node = HolderChild(axis, group);
        return node is { HasAttributes: false } && node.Elements().Take(2).ToArray() is [var middle] &&
            middle.Name == block && !middle.HasAttributes && middle.Elements().Take(2).ToArray() is [var end] &&
            end.Name == leaf && !end.HasAttributes && !end.HasElements && string.IsNullOrWhiteSpace(node.Value);
    }

    private static bool TryReadToolPoint(XElement dimensions, string name, string number,
        out (double X, double Y, double Z) point)
    {
        point = default;
        var group = HolderChild(dimensions, name);
        bool axial = name == "AxialTools";
        // Nine slots and four common fields. The axial block also has StepY and Thickness.
        if (group is null || group.Attributes().Any(a => a.Name != "Expanded") ||
            group.Elements().Count() != (axial ? 15 : 13) ||
            !Zero(group, "OffsetX") || !Zero(group, "OffsetY") || !Zero(group, "OffsetZ") ||
            !Zero(group, "Step") || axial && (!Zero(group, "StepY") || Value(group, "Thickness") is null))
            return false;

        for (int i = 2; i <= 9; i++)
            if (HolderChild(group, $"Tool{i}") is not { HasAttributes: false } other ||
                other.Elements().Count() != 1 || Value(other, "Enabled") != "False")
                return false;

        return HolderChild(group, "Tool1") is { HasAttributes: false } tool && tool.Elements().Count() == 5 &&
            Value(tool, "Enabled") == "True" && Value(tool, "N") == number &&
            Coordinate(tool, "X", out point.X) && Coordinate(tool, "Y", out point.Y) &&
            Coordinate(tool, "Z", out point.Z);

        static bool Zero(XElement parent, string field) => Coordinate(parent, field, out var value) && value == 0;
        static bool Coordinate(XElement parent, string field, out double value) =>
            double.TryParse(Value(parent, field)?.Replace(',', '.'), NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        static string? Value(XElement parent, string field) =>
            HolderChild(parent, field) is { HasElements: false } node && string.IsNullOrWhiteSpace(node.Value) &&
            node.Attributes().All(a => a.Name == "DefaultValue" || a.Name == "Visible")
                ? (string?)node.Attribute("DefaultValue") : null;
    }
}
