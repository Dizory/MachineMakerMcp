using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed record KinematicPlan(XDocument Doc, string Name, string Group, string XmlType, string? XmlGroup,
    int Nodes, int Axes, Dictionary<string, KinematicImage> Bindings, Dictionary<string, double[]> Transforms)
{
    internal Dictionary<string, (string Path, string Hash)> OriginalHulls { get; init; } = new();
}

public static partial class OsdTools
{
    internal static XDocument LoadDraftXml(byte[] bytes)
    {
        using var buffer = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(buffer, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = LinksXmlLimit
        });
        return XDocument.Load(reader);
    }

    private static async Task<KinematicPlan> PrepareKinematics(JsonElement definition, string id, Guid guid,
        bool generateCh, CancellationToken token)
    {
        if (definition.ValueKind != JsonValueKind.Object || !definition.TryGetProperty("template", out _))
        {
            var tree = KinematicTree.Parse(definition);
            return new(KinematicXml.Build(tree, definition, id, guid), tree.Name, tree.Group, "AbstractMachine",
                KinematicXml.Group(tree), tree.Nodes.Length, tree.Nodes.Count(n => n.Address != null),
                tree.Nodes.Where(n => n.Image != null).ToDictionary(n => n.Id, n => n.Image!),
                KinematicPoses.ImageTransforms(tree));
        }
        var fields = KinematicTree.Fields(definition, "definition", "name", "template", "images", "axes", "collisionPairs", "hulls");
        var template = KinematicTree.Fields(fields["template"], "template", "path", "sha256");
        string path = KinematicTree.ReadText(template["path"], "template.path");
        string hash = KinematicTree.ReadText(template["sha256"], "template.sha256");
        var xml = await Snapshot(path, hash.ToLowerInvariant(), token, ".xml", limit: LinksXmlLimit);
        ParseLinks(xml, token, includeSchemaPaths: true);
        return PrepareTemplate(LoadDraftXml(xml), fields, definition, id, guid, generateCh, Path.GetDirectoryName(Path.GetFullPath(path))!);
    }

    private static KinematicPlan PrepareTemplate(XDocument doc, Dictionary<string, JsonElement> fields,
        JsonElement definition, string id, Guid guid, bool generateCh, string folder)
    {
        string name = KinematicTree.ReadText(fields["name"], "name");
        if (doc.Root is not { } root || root.Name != "SCCollection" ||
            root.Elements("SCType").Where(n => n.Element("Schema") != null).ToArray() is not [var machine] ||
            (string?)machine.Attribute("Enabled") != "True" ||
            (string?)machine.Attribute("Type") is not { } type ||
            type is not ("AbstractMachine" or "SwissLathe2ChannelTemplate") ||
            machine.Elements("Schema").ToArray() is not [var schema] ||
            machine.Elements("MachineStateParameters").ToArray() is not [var state])
            throw new McpException("KINEMATIC_TEMPLATE_LAYOUT");
        root.SetAttributeValue("ID", "");
        root.Elements("SCType").Where(e => (string?)e.Attribute("ID") == "SchemeContentHash").Remove();
        machine.SetAttributeValue("ID", id);
        machine.SetAttributeValue("Caption", name);
        foreach (var (key, value) in new[] { ("GUID", guid.ToString("B")), ("Name", name) })
        {
            if (machine.Elements(key).ToArray() is not [var field]) throw new McpException("KINEMATIC_TEMPLATE_LAYOUT");
            field.SetAttributeValue("DefaultValue", value);
        }
        foreach (var meta in schema.Elements("SCType").Where(e => (string?)e.Attribute("ID") == "MechanismGuid"))
            meta.SetAttributeValue("DefaultValue", guid.ToString("D"));
        machine.Elements().Where(e => KinematicCollisions.Id(e) == "MachineMakerVersion").Remove();
        machine.Elements("Image").Remove();
        root.Descendants("SCType").Where(e => (string?)e.Attribute("ID") == "CADFiles").Remove();
        // Never follow paths in a template. Only the caller's pinned local bindings are opened.
        if (fields["images"].ValueKind != JsonValueKind.Object) throw new McpException("KINEMATIC_TEMPLATE_IMAGES");
        var bindings = new Dictionary<string, KinematicImage>(StringComparer.Ordinal);
        var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in fields["images"].EnumerateObject())
        {
            if (item.Name != "Schema") KinematicTree.CheckId(item.Name, "images");
            var image = KinematicTree.ParseImage(item.Value, "images." + item.Name);
            if (image.Frame != "local" || !available.Add(item.Name))
                throw new McpException("KINEMATIC_TEMPLATE_IMAGE: " + item.Name);
            bindings.Add(item.Name, image);
        }
        var hulls = new Dictionary<string, (string Path, string Hash)>(StringComparer.Ordinal);
        if (fields["hulls"].ValueKind != JsonValueKind.Undefined)
        {
            if (generateCh || fields["hulls"].ValueKind != JsonValueKind.Object)
                throw new McpException("KINEMATIC_TEMPLATE_HULLS");
            foreach (var item in fields["hulls"].EnumerateObject())
            {
                var pin = KinematicTree.Fields(item.Value, "hulls." + item.Name, "path", "sha256");
                if (!bindings.ContainsKey(item.Name) || !hulls.TryAdd(item.Name,
                    (KinematicTree.ReadText(pin["path"], "hulls.path"),
                     KinematicTree.ReadText(pin["sha256"], "hulls.sha256").ToLowerInvariant())))
                    throw new McpException("KINEMATIC_TEMPLATE_HULL: " + item.Name);
            }
        }
        foreach (var link in root.Descendants("ImageFile"))
        {
            string key = KinematicCollisions.Id(link.Parent!);
            if (link.HasElements || !string.IsNullOrWhiteSpace(link.Value) ||
                !bindings.ContainsKey(key) || !available.Remove(key))
                throw new McpException("KINEMATIC_TEMPLATE_BINDING: " + key);
            if (hulls.TryGetValue(key, out var hull))
            {
                // Allow reuse only for the exact local OSD/CH siblings named by the source.
                bool Original(string attribute, string path) =>
                    (string?)link.Attribute(attribute) is { Length: > 0 } relative &&
                    !Path.IsPathRooted(relative) && !relative.Split('/', '\\').Contains("..") &&
                    string.Equals(Path.GetFullPath(relative, folder), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
                if (!Original("DefaultValue", bindings[key].Path) || !Original("CHFileName", hull.Path) ||
                    !string.Equals(Path.ChangeExtension(bindings[key].Path, ".ch"), hull.Path, StringComparison.OrdinalIgnoreCase))
                    throw new McpException("KINEMATIC_TEMPLATE_HULL_MISMATCH: " + key);
            }
            else if (!generateCh && !string.IsNullOrWhiteSpace((string?)link.Attribute("CHFileName")))
                throw new McpException("KINEMATIC_TEMPLATE_REQUIRES_CH");
            link.SetAttributeValue("CHFileName", null);
            link.SetAttributeValue("DefaultValue", $@"Images\{key}.osd");
        }
        if (available.Count != 0) throw new McpException("KINEMATIC_TEMPLATE_UNUSED_IMAGE: " + available.First());
        ApplyAxes(state, fields["axes"]);
        KinematicCollisions.Apply(machine, definition);
        string? group = (string?)machine.Element("Group")?.Attribute("DefaultValue");
        return new(doc, name, type == "SwissLathe2ChannelTemplate" ? "Swiss" : group ?? "Inherited", type, group,
            schema.DescendantsAndSelf().Count(e => e == schema || e.Element("ImageFile") != null ||
                (string?)e.Attribute("Type") is "TMachineAxis" or "TMachineNode" or "TToolHolderNode"
                or "TWorkpieceHolderNode" or "TLatheCutterHolder" or "TMillToolHolder"),
            state.Elements().Count(e => e.HasElements), bindings, new()) { OriginalHulls = hulls };
    }

    private static void ApplyAxes(XElement state, JsonElement overrides)
    {
        if (overrides.ValueKind == JsonValueKind.Undefined) return;
        if (overrides.ValueKind != JsonValueKind.Array) throw new McpException("KINEMATIC_TEMPLATE_AXES");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in overrides.EnumerateArray())
        {
            var f = KinematicTree.Fields(input, "axes", "id", "min", "max", "home", "design");
            string id = KinematicTree.ReadText(f["id"], "axes.id");
            if (!seen.Add(id) || state.Elements().Where(e => KinematicCollisions.Id(e) == id).ToArray()
                is not [var axis] || !axis.HasElements)
                throw new McpException("KINEMATIC_TEMPLATE_AXIS: " + id);
            double? Update(string key, string property)
            {
                if (axis.Elements(property).Count() > 1) throw new McpException("KINEMATIC_TEMPLATE_AXIS: " + id);
                var field = axis.Element(property);
                if (f[key].ValueKind == JsonValueKind.Undefined)
                {
                    if (field == null) return null;
                    if (!double.TryParse((string?)field.Attribute("DefaultValue"), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var old) || !double.IsFinite(old))
                        throw new McpException("KINEMATIC_TEMPLATE_AXIS_VALUE: " + id);
                    return old;
                }
                if (f[key].ValueKind != JsonValueKind.Number || !f[key].TryGetDouble(out var value) ||
                    !float.IsFinite((float)value)) throw new McpException("KINEMATIC_TEMPLATE_AXIS_VALUE: " + id);
                if (field == null) axis.Add(field = new XElement(property));
                field.SetAttributeValue("DefaultValue", value);
                return value;
            }
            var min = Update("min", "Min");
            var max = Update("max", "Max");
            var home = Update("home", "InitialValue");
            Update("design", "DesignTimeValue");
            if (min > max || home < min || home > max)
                throw new McpException("KINEMATIC_TEMPLATE_LIMITS: " + id);
        }
    }
}
