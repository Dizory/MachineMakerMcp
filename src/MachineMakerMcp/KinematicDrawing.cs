using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicDrawing
{
    private static readonly string[] Views = ["", "Front", "Side", "Top"];
    private static readonly string[] Orientations = ["Auto", "Horizontal", "Vertical"];
    internal static bool ValidColor(string color) => Regex.IsMatch(color, @"\A#[0-9a-fA-F]{6}\z");

    private static McpException Invalid(string key) => new("KINEMATIC_DRAWING: " + key);
    private static XElement Item(string id, object? value = null, string? caption = null) =>
        new("SCType", new XAttribute("ID", id), new XAttribute("Caption", caption ?? id),
            new XAttribute("Type", value == null ? "ComplexType" : value is string ? "String" : "Double"),
            value == null ? null : new XAttribute("DefaultValue", value));

    internal static void Apply(XElement schema, JsonElement list)
    {
        if (list.ValueKind == JsonValueKind.Undefined) return;
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 256)
            throw Invalid("expected up to 256 dimensions");
        var prior = schema.Elements().Where(e => KinematicCollisions.Id(e) == "DrawingDimensions").ToArray();
        if (prior.Length > 1 || prior.Any(e => KinematicTemplateEditor.Type(e) != "ComplexType"))
            throw Invalid("DrawingDimensions");
        var root = Item("DrawingDimensions");
        int index = 0;
        foreach (var row in list.EnumerateArray())
        {
            var fields = KinematicTree.Fields(row, "drawingDimensions", "view", "orientation", "offset", "lineColor",
                "textColor", "lineWidth", "textSize", "first", "second");
            int view = Array.IndexOf(Views, KinematicTree.ReadText(fields["view"], "view"));
            int orientation = Array.IndexOf(Orientations, KinematicTree.ReadText(fields["orientation"], "orientation", "Auto"));
            if (view < 1 || orientation < 0) throw Invalid("view or orientation");
            var dimension = Item("Dimension" + index++, caption: "Dimension");
            dimension.Add(Item("View", view), Item("Orientation", orientation),
                Item("Offset", fields["offset"].ValueKind == JsonValueKind.Undefined ? 0f : Number(fields["offset"])));
            foreach (var (key, name) in new[] { ("lineColor", "LineColor"), ("textColor", "TextColor") })
            {
                if (fields[key].ValueKind == JsonValueKind.Undefined) continue;
                string color = KinematicTree.ReadText(fields[key], key);
                if (!ValidColor(color)) throw Invalid(key);
                dimension.Add(Item(name, color));
            }
            foreach (var (key, name) in new[] { ("lineWidth", "LineWidth"), ("textSize", "TextSize") })
            {
                if (fields[key].ValueKind == JsonValueKind.Undefined) continue;
                float size = Number(fields[key]);
                if (size <= 0) throw Invalid(key);
                dimension.Add(Item(name, size));
            }
            dimension.Add(Anchor("FirstAnchor", fields["first"]), Anchor("SecondAnchor", fields["second"]));
            root.Add(dimension);
        }
        prior.Remove();
        if (index != 0) schema.Add(root);

        XElement Anchor(string id, JsonElement entry)
        {
            var anchor = Item(id);
            if (entry.ValueKind == JsonValueKind.Array) anchor.Add(Vector("WorldPoint", entry));
            else
            {
                var fields = KinematicTree.Fields(entry, id, "node", "local", "world");
                string node = KinematicTree.ReadText(fields["node"], "node");
                var elements = schema.Descendants().Where(OsdTools.IsBranchElement).ToArray();
                if (elements.Where(e => KinematicCollisions.Id(e) == node).ToArray() is not [var owner] ||
                    owner.Attribute("IsFloor") != null || KinematicApplications.IsHolder(owner) ||
                    KinematicTemplateEditor.Type(owner) == "TWorkpieceHolderNode") throw Invalid(node);
                string name = (string?)owner.Attribute("Caption") ?? node;
                var mechanism = owner.AncestorsAndSelf().Select(e => Value(e, "MechanismGuid")).FirstOrDefault(v => v != null);
                if (!Guid.TryParse(mechanism, out _) || elements.Count(e =>
                    ((string?)e.Attribute("Caption") ?? KinematicCollisions.Id(e)) == name) != 1)
                    throw Invalid("node name or mechanism");
                anchor.Add(Item("MechanismGuid", mechanism), Item("NodeName", name),
                    Vector("LocalPoint", fields["local"]), Vector("WorldPoint", fields["world"]));
            }
            return anchor;
        }

        static float Number(JsonElement input) => input.ValueKind == JsonValueKind.Number &&
            input.TryGetSingle(out float value) && float.IsFinite(value) ? value : throw Invalid("number");

        static XElement Vector(string name, JsonElement point)
        {
            if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 3) throw Invalid(name);
            var element = Item(name);
            for (int i = 0; i < 3; i++) element.Add(Item("XYZ"[i].ToString(), Number(point[i])));
            return element;
        }
    }

    private static string? Value(XElement? node, string key) => (string?)Child(node, key)?.Attribute("DefaultValue");
    private static XElement? Child(XElement? node, string key) =>
        node?.Elements().FirstOrDefault(e => KinematicCollisions.Id(e) == key);

    internal static object[]? Describe(XElement schema)
    {
        string? Choice(XElement row, string key, string[] options) =>
            int.TryParse(Value(row, key), out int n) && (uint)n < options.Length ? options[n] : null;
        static double? Number(XElement? node, string key) =>
            double.TryParse(Value(node, key), NumberStyles.Float, CultureInfo.InvariantCulture, out double n) &&
            double.IsFinite(n) ? n : null;
        static double?[]? Vector(XElement? element) =>
            element == null ? null : "XYZ".Select(c => Number(element, c.ToString())).ToArray();
        static object Anchor(XElement? element) => new
        {
            nodeName = Value(element, "NodeName"), mechanismGuid = Value(element, "MechanismGuid"),
            local = Vector(Child(element, "LocalPoint")), world = Vector(Child(element, "WorldPoint"))
        };
        return Child(schema, "DrawingDimensions")?.Elements().Select(row => (object)new
        {
            view = Choice(row, "View", Views), orientation = Choice(row, "Orientation", Orientations),
            offset = Number(row, "Offset"), lineColor = Value(row, "LineColor"), textColor = Value(row, "TextColor"),
            lineWidth = Number(row, "LineWidth"), textSize = Number(row, "TextSize"),
            first = Anchor(Child(row, "FirstAnchor")), second = Anchor(Child(row, "SecondAnchor"))
        }).ToArray();
    }

    internal static void RenameNode(XElement schema, XElement node, string? newName)
    {
        if (Child(schema, "DrawingDimensions") is not { } drawing) return;
        string name = (string?)node.Attribute("Caption") ?? KinematicCollisions.Id(node);
        var links = drawing.Descendants().Where(n => KinematicCollisions.Id(n) == "NodeName" &&
            (string?)n.Attribute("DefaultValue") == name).ToArray();
        if (links.Length == 0) return;
        if (newName == null || schema.Descendants().Any(n => n != node && OsdTools.IsBranchElement(n) &&
            ((string?)n.Attribute("Caption") ?? KinematicCollisions.Id(n)) is { } caption &&
            (caption == name || caption == newName))) throw Invalid("replace drawingDimensions before removing or renaming " + name);
        foreach (var link in links) link.SetAttributeValue("DefaultValue", newName);
    }

    internal static void Rebind(XElement schema, string? previous, string current)
    {
        if (!Guid.TryParse(previous, out var guid) || Child(schema, "DrawingDimensions") is not { } drawing) return;
        foreach (var e in drawing.Descendants().Where(n => KinematicCollisions.Id(n) == "MechanismGuid"))
            if (Guid.TryParse((string?)e.Attribute("DefaultValue"), out var old) && old == guid)
                e.SetAttributeValue("DefaultValue", current);
    }
}
