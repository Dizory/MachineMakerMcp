using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class KinematicStandard
{
    // Resolve only registered installation classes. The input XML never chooses another file to load.
    internal static (XDocument Doc, string Hash) ExpandInherited(XDocument local, XElement machine,
        string? expectedHash, JsonElement properties = default)
    {
        if (TypeName(machine) is not { } standard || !CanResolve(standard))
            throw new McpException("KINEMATIC_INHERITED_CLASS");
        var (stock, hash) = Read(standard, expectedHash);
        var doc = MergeInherited(stock, local, machine);
        KinematicStandardProperties.Apply(stock, doc.Root!.Element("SCType")!, properties);
        return (doc, hash);
    }

    internal static XDocument MergeInherited(XElement stock, XDocument local, XElement machine)
    {
        const string invalid = "KINEMATIC_INHERITED_LAYOUT";
        if (local.Root is not { } root || root.Name != "SCCollection" ||
            machine.Parent != root || machine.Name != "SCType" ||
            TypeName(machine) != AttributeName(stock, "ID") ||
            !bool.TryParse((string?)machine.Attribute("Enabled"), out bool enabled) || !enabled ||
            root.Elements().Any(e => e != machine && (e.Name != "SCType" ||
                AttributeName(e, "ID") is not ("SchemeContentHash" or "MachineMakerVersion" or "CADFiles"))) ||
            machine.Elements("Schema").Count() != 1 || machine.Elements("MachineStateParameters").Count() > 1 ||
            machine.Descendants().Any(n => n.Ancestors().Take(161).Count() > 160))
            throw new McpException(invalid);
        var doc = ProjectExpanded(stock, "Draft", "Draft", Guid.Empty);
        var result = doc.Root!.Element("SCType")!;
        foreach (var attribute in machine.Attributes())
            if (attribute.Name != "Type" && attribute.Name != "type")
                result.SetAttributeValue(attribute.Name, attribute.Value);
        Merge(result, machine);
        // Keep collection metadata for the normal template validation and cleanup, including CAD checks.
        foreach (var field in root.Elements().Where(e => e != machine)) doc.Root!.Add(new XElement(field));
        return doc;

        static void Merge(XElement target, XElement layer)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in layer.Elements())
            {
                string key = KinematicCollisions.Id(field);
                if (field.Name.Namespace != XNamespace.None || !Identifier(key) || !keys.Add(key) ||
                    key is "SCInclude" or "Include" or "Import" || field.Name == "SCInclude")
                    throw new McpException(invalid + ": " + key);
                var matches = target.Elements().Where(n =>
                    string.Equals(KinematicCollisions.Id(n), key, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length == 0)
                {
                    if (field.Descendants().Any(n => n.Name == "SCInclude")) throw new McpException(invalid);
                    target.Add(new XElement(field));
                    continue;
                }
                if (matches.Length != 1 || KinematicCollisions.Id(matches[0]) != key)
                    throw new McpException(invalid + ": ambiguous " + key);
                var old = matches[0];
                if (field.Name == "SCArray" || field.Name == "ImageFile")
                {
                    old.ReplaceWith(new XElement(field));
                    continue;
                }
                if (field.Name == "SCType" && old.Name != "SCType" ||
                    field.Attributes().Any(a => a.Name == "type" || a.Name == "Type") &&
                    (TypeName(field) == null || TypeName(old) != TypeName(field)) ||
                    field.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)) &&
                    (old.HasElements || field.HasElements))
                    throw new McpException(invalid + ": conflicting " + key);
                foreach (var a in field.Attributes())
                    if (a.Name != "type" && a.Name != "Type") old.SetAttributeValue(a.Name, a.Value);
                if (field.HasElements) Merge(old, field);
                else if (!string.IsNullOrWhiteSpace(field.Value)) old.Value = field.Value;
            }
        }
    }
}
