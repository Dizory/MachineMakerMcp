using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicApplications
{
    internal static readonly string[] Names =
    [
        "MillTool", "JetCutter", "Cutter6D", "Welder", "AdditiveTool", "LatheCutter",
        "Gripper", "HeatTreatment", "Painter", "Wire"
    ];

    internal static string[]? Parse(JsonElement input, string? holderClass, string? toolType = null)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return null;
        if (holderClass != "TToolHolderNode" || toolType != null || input.ValueKind != JsonValueKind.Array ||
            input.GetArrayLength() is 0 || input.GetArrayLength() > Names.Length)
            throw new McpException("KINEMATIC_APPLICATIONS: use a custom tool holder without toolType");
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in input.EnumerateArray())
        {
            string key = KinematicTree.ReadText(item, "applications");
            if (!Names.Contains(key, StringComparer.Ordinal) || !selected.Add(key))
                throw new McpException("KINEMATIC_APPLICATIONS: " + key);
        }
        return selected.ToArray();
    }

    internal static void Write(XElement holder, string[] selected)
    {
        var existing = holder.Elements().Where(e => KinematicCollisions.Id(e) == "SupportedToolTypes").ToArray();
        if (existing.Length > 1) throw new McpException("KINEMATIC_APPLICATIONS: ambiguous SupportedToolTypes");
        var target = existing.SingleOrDefault() ?? new XElement("SupportedToolTypes");
        if (target.Parent == null) holder.Add(target);
        foreach (string key in Names)
        {
            var fields = target.Elements().Where(e => KinematicCollisions.Id(e) == key).ToArray();
            if (fields.Length > 1 || fields.Length == 1 && (fields[0].HasElements || !string.IsNullOrWhiteSpace(fields[0].Value)))
                throw new McpException("KINEMATIC_APPLICATIONS: ambiguous " + key);
            bool enabled = selected.Contains(key, StringComparer.Ordinal);
            if (fields.Length == 0) target.Add(KinematicSettings.Value(key, enabled.ToString()));
            else fields[0].SetAttributeValue("DefaultValue", enabled.ToString());
        }
    }

    internal static bool IsHolder(XElement n) => ((string?)n.Attribute("Type") ?? (string?)n.Attribute("type")) is
        "TToolHolderNode" or "TMillToolHolder" or "TLatheCutterHolder" or "TCutter6DToolHolder";

    internal static void ValidateLinks(XElement schema)
    {
        var links = schema.DescendantsAndSelf().Attributes("VisToolHolderID").ToArray();
        if (links.Length == 0) return;
        var nodes = schema.Descendants().Where(OsdTools.IsBranchElement).ToLookup(KinematicCollisions.Id,
            StringComparer.OrdinalIgnoreCase);
        foreach (var link in links)
            if (link.Parent?.Name != "Visible" || link.Parent.Parent?.Name != "VisualProperties" ||
                nodes[link.Value].ToArray() is not [var holder] || !IsHolder(holder) ||
                KinematicCollisions.Id(holder) != link.Value)
                throw new McpException("KINEMATIC_VISIBILITY: missing or ambiguous holder");
    }

    internal static void Link(XElement node, string? holder)
    {
        if (node.Elements("VisualProperties").Skip(1).Any() ||
            node.Elements("VisualProperties").Elements("Visible").Skip(1).Any())
            throw new McpException("KINEMATIC_VISIBILITY: ambiguous fields");
        var visual = node.Element("VisualProperties");
        if (visual == null && holder != null) node.Add(visual = new XElement("VisualProperties"));
        if (visual == null) return;
        var visible = visual.Element("Visible");
        if (visible == null && holder != null) visual.Add(visible = KinematicSettings.Value("Visible", "True"));
        visible?.SetAttributeValue("VisToolHolderID", holder);
    }
}
