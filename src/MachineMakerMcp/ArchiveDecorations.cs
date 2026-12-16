using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp;

internal sealed partial class AssemblyArchive
{
    private static string[] ApplyArchiveDecorations(XElement root, XElement scheme, JsonElement definition, string[] schemeOnly)
    {
        if (scheme.Element("Schema") is not { } schema) return schemeOnly;
        var index = Objects(root);
        var owner = Resolve(root.Element(AssemblyNs + "Mechanisms")!.Elements().First(), index);
        var parts = ArchiveChannelObjects(owner, index).Where(entry => !entry.IsConnector).ToArray();
        var byName = parts.ToLookup(part => part.Name, StringComparer.Ordinal);
        var authoredNodes = definition.TryGetProperty("nodes", out var nodes)
            ? nodes.EnumerateArray().ToDictionary(node => node.GetProperty("id").GetString()!, StringComparer.Ordinal)
            : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        bool hasDrawing = definition.TryGetProperty("drawingDimensions", out _);
        bool hasVisual = definition.TryGetProperty("visual", out _);
        bool swiss = TypeName(owner) == "SwissType2FBMachine";
        var remaining = schemeOnly.Where(path => path is not ("drawingDimensions" or "visual")).ToList();

        var schemaNodes = schema.DescendantsAndSelf().Where(e => e == schema || e.Element("VisualProperties") != null ||
            OsdTools.IsBranchElement(e) || swiss && e.Name.LocalName.StartsWith("Axis", StringComparison.Ordinal))
            .Where(e => !e.AncestorsAndSelf().Any(node => node.Attribute("IsFloor") != null)).ToArray();
        if (hasDrawing && SchemeDecorationChild(schema, "DrawingDimensions") is { } dimensions)
        {
            var list = root.Element(AssemblyNs + "DrawingDimensions")!;
            int position = 0;
            foreach (var dimension in dimensions.Elements())
            {
                var row = DrawingRow(dimension);
                if (row == null) remaining.Add($"drawingDimensions[{position}]");
                else list.Add(row);
                position++;
            }
        }

        foreach (var source in schemaNodes)
        {
            if (source.Element("VisualProperties") is not { } properties) continue;
            bool modelColor = bool.TryParse((string?)properties.Attribute("Use3DModelColors"), out bool useModel) && useModel;
            var color = properties.Element("Color");
            if (!modelColor && color == null && properties.Element("Transparence") == null &&
                properties.Element("Visible") == null && properties.Attribute("ClickThrough") == null) continue;
            var part = FindPart(source);
            var reference = Child(part?.Element, "VisualModel");
            if (reference == null || ChannelNil(reference) && reference.Attribute(References + "Ref") == null)
            {
                if (hasVisual) remaining.Add("visual." + KinematicCollisions.Id(source));
                continue;
            }
            var visual = Resolve(reference, index);
            if ((modelColor || color != null) && Child(visual, "SkinColor") is { } skinColor)
            {
                var skin = Resolve(skinColor, index);
                foreach (string component in new[] { "r", "g", "b" })
                    skin.SetElementValue(Unity + component, modelColor ? 0.6 : ValueNumber(color, component.ToUpperInvariant()));
                skin.SetElementValue(Unity + "a", 1);
            }
            if (DecorationValue(properties, "Visible") is { } visible)
                Child(visual, "m_Visibility")!.Value = visible.ToLowerInvariant();
            if (DecorationValue(properties, "Transparence") != null)
                Child(visual, "m_Transparence")!.SetValue(ValueNumber(properties, "Transparence"));
            if (bool.TryParse((string?)properties.Attribute("ClickThrough"), out bool clickThrough))
                Child(visual, "ClickThrough")!.SetValue(clickThrough);
        }
        return remaining.ToArray();

        ArchiveChannelObject? FindPart(XElement source)
        {
            string id = KinematicCollisions.Id(source);
            if (source == schema) id = swiss ? "Schema" : "Base";
            if (swiss && id is "AxisX1" or "AxisY1" or "AxisZ1" or "AxisC1" or "AxisX2" or "AxisY2" or "AxisZ2" or "AxisC2" or "AxisB" &&
                Child(owner, id[4..]) is { } role)
            {
                var node = Resolve(role, index);
                return parts.SingleOrDefault(part => part.Element == node);
            }
            return byName[id].Take(2).ToArray() is [var match] ? match : null;
        }

        XElement? DrawingRow(XElement dimension)
        {
            var first = Anchor("First");
            var second = Anchor("Second");
            if (first == null || second == null) return null;
            var members = first.Concat(second).Concat(new[]
            {
                new XElement(AssemblyNs + "View", ValueNumber(dimension, "View")),
                new XElement(AssemblyNs + "Orientation", ValueNumber(dimension, "Orientation")),
                new XElement(AssemblyNs + "Offset", ValueNumber(dimension, "Offset")),
                new XElement(AssemblyNs + "LineWidth", ValueNumber(dimension, "LineWidth")),
                new XElement(AssemblyNs + "TextSize", ValueNumber(dimension, "TextSize")),
                OptionalText(AssemblyNs + "LineColor", DecorationValue(dimension, "LineColor")),
                OptionalText(AssemblyNs + "TextColor", DecorationValue(dimension, "TextColor"))
            });
            return new XElement(AssemblyNs + "DrawingDimensionData", members.OrderBy(e => e.Name.LocalName, StringComparer.Ordinal));

            XElement[]? Anchor(string prefix)
            {
                var anchor = SchemeDecorationChild(dimension, prefix + "Anchor");
                var name = DecorationValue(anchor, "NodeName");
                double[] local = Coordinates(SchemeDecorationChild(anchor, "LocalPoint"));
                double[] world = Coordinates(SchemeDecorationChild(anchor, "WorldPoint"));
                string? guid = null;
                if (name != null)
                {
                    var matches = schemaNodes.Where(node => ((string?)node.Attribute("Caption") ?? KinematicCollisions.Id(node)) == name)
                        .Take(2).ToArray();
                    if (matches is not [var source] || FindPart(source) is not { } part || !Guid.TryParse(part.Guid, out _))
                        return null;
                    guid = part.Guid;
                    // XML dimensions are authored in the tree's local frame.
                    // Ordinary rotary joints gain a basis in the archive; the
                    // native Swiss B preview already uses the archive basis.
                    string id = KinematicCollisions.Id(source);
                    if (!swiss && authoredNodes.TryGetValue(id, out var authored) && authored.GetProperty("kind").GetString() == "rotary")
                        local = RotateLocalPoint(part.Element, local);
                }
                return
                [
                    VectorField(prefix + "LocalPoint", local), OptionalText(AssemblyNs + prefix + "NodeGuid", guid),
                    VectorField(prefix + "WorldPoint", world)
                ];
            }
        }

        double[] RotateLocalPoint(XElement part, double[] point)
        {
            var pose = Resolve(Child(part, "Location"), index);
            var matrix = Resolve(Child(pose, "Matrix"), index);
            return Enumerable.Range(0, 3).Select(column => Enumerable.Range(0, 3).Sum(row =>
                (double?)Child(matrix, $"m{row}{column}") * point[row] ?? 0)).ToArray();
        }
    }

    private static XElement OptionalText(XName name, string? text) =>
        new(name, text == null ? new XAttribute(Instance + "nil", true) : text);

    private static XElement VectorField(string name, double[] vector) =>
        new(AssemblyNs + name, "xyz".Select((key, i) => new XElement(Unity + key.ToString(), vector[i])));

    private static double[] Coordinates(XElement? element) =>
        "XYZ".Select(key => ValueNumber(element, key.ToString())).ToArray();

    private static double ValueNumber(XElement? element, string key) =>
        double.TryParse(DecorationValue(element, key), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? value : 0;

    private static string? DecorationValue(XElement? element, string key) =>
        (string?)SchemeDecorationChild(element, key)?.Attribute("DefaultValue");

    private static XElement? SchemeDecorationChild(XElement? element, string key) =>
        element?.Elements().FirstOrDefault(child => KinematicCollisions.Id(child) == key);
}
