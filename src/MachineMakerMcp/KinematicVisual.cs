using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicVisual
{
    private const string Error = "KINEMATIC_VISUAL_COLOR";
    private const string ModelColors = "Use3DModelColors";
    private static readonly string[] Components = ["R", "G", "B"];

    internal static void Apply(XElement machine, JsonElement input, IReadOnlyCollection<XElement>? inheritedNodes = null,
        IReadOnlyCollection<KinematicPalettes.Palette>? palettes = null)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return;
        if (inheritedNodes == null && KinematicTemplateEditor.Type(machine) != "AbstractMachine")
            throw new McpException(Error + ": expand the inherited template before editing colors");
        var fields = KinematicTree.Fields(input, "visual", "color", "palette", "nodes");
        if (machine.Elements("Schema").ToArray() is not [var schema]) throw new McpException(Error + ": Schema");
        var candidates = SelectNodes(schema, inheritedNodes).ToArray();
        var assignments = new Dictionary<XElement, float[]?>();
        if (fields["palette"].ValueKind != JsonValueKind.Undefined)
        {
            if (fields["color"].ValueKind != JsonValueKind.Undefined)
                throw new McpException(Error + ": use visual.palette or visual.color");
            string name = KinematicTree.ReadText(fields["palette"], "visual.palette");
            var mode = PaletteMode(machine);
            var definitions = palettes ?? KinematicPalettes.Load();
            if (definitions.Where(p => p.AssemblyMode == mode && p.Name == name).ToArray() is not [var palette])
                throw new McpException(Error + ": palette unavailable for " + mode + ": " + name);
            foreach (var (node, rgb) in PaletteColors(schema, candidates, palette))
                assignments.Add(node, IsModelColor(rgb) ? null : rgb);
        }
        if (fields["color"].ValueKind != JsonValueKind.Undefined)
        {
            var color = ParseColor(fields["color"], "visual.color");
            foreach (var node in candidates) assignments.Add(node, color);
        }
        if (fields["nodes"].ValueKind != JsonValueKind.Undefined)
        {
            if (fields["nodes"].ValueKind != JsonValueKind.Array || fields["nodes"].GetArrayLength() > candidates.Length)
                throw new McpException(Error + ": visual.nodes");
            var ids = candidates.ToLookup(KinematicCollisions.Id, StringComparer.OrdinalIgnoreCase);
            var paths = candidates.ToLookup(node => Path(schema, node), StringComparer.OrdinalIgnoreCase);
            var edited = new HashSet<XElement>();
            foreach (var entry in fields["nodes"].EnumerateArray())
            {
                var options = KinematicTree.Fields(entry, "visual.nodes", "id", "color");
                string id = KinematicTree.ReadText(options["id"], "visual.nodes.id");
                bool fullPath = id.Contains('/');
                if ((fullPath ? paths[id] : ids[id]).ToArray() is not [var node] ||
                    id != (fullPath ? Path(schema, node) : KinematicCollisions.Id(node)) || !edited.Add(node))
                    throw new McpException(Error + ": unknown, ambiguous or repeated node " + id);
                assignments[node] = ParseColor(options["color"], "visual.nodes.color");
            }
        }
        if (assignments.Count == 0) throw new McpException(Error + ": set a palette, color or node colors");

        // Check the entire request before altering the tree or replacing a prior color.
        var edits = assignments.Select(entry =>
        {
            bool validVisual = TryChild(entry.Key, "VisualProperties", out var visual);
            XElement? old = null;
            if (!validVisual || visual != null && (!TryChild(visual, "Color", out old) ||
                visual.Attributes().Any(a => a.Name.LocalName.Equals(ModelColors, StringComparison.OrdinalIgnoreCase) &&
                    a.Name != ModelColors))) throw new McpException(Error + ": " + Path(schema, entry.Key));
            return (Node: entry.Key, Rgb: entry.Value, Visual: visual, Old: old);
        }).ToArray();

        foreach (var (node, rgb, prior, old) in edits)
        {
            var visual = prior ?? new XElement("VisualProperties");
            if (prior == null) node.Add(visual);
            if (rgb == null)
            {
                visual.SetAttributeValue(ModelColors, "True");
                old?.Remove();
                continue;
            }

            // The MM19 reader checks the overrides only when this flag is absent or false.
            visual.SetAttributeValue(ModelColors, null);
            var color = new XElement("Color", Components.Select((name, i) =>
                KinematicSettings.Value(name, rgb[i].ToString("R", CultureInfo.InvariantCulture))));
            if (old == null) visual.Add(color);
            else old.ReplaceWith(color);
        }
    }

    internal static object? Describe(XElement machine, IReadOnlyCollection<XElement>? inheritedNodes = null)
    {
        if (machine.Elements("Schema").ToArray() is not [var schema]) return null;
        // An inherited override may lack a Type even when it already holds an explicit color.
        var nodes = SelectNodes(schema, inheritedNodes, includeUntyped: true)
            .Select(node => (Id: Path(schema, node), Color: ReadColor(node)))
            .Where(node => node.Color != null)
            .GroupBy(node => node.Id, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1)
            .Select(group => group.First()).Select(node => new { id = node.Id, color = node.Color }).ToArray();
        return nodes.Length == 0 ? null : new { nodes };
    }

    private static object? ReadColor(XElement node)
    {
        if (!TryChild(node, "VisualProperties", out var visual) || visual == null) return null;
        if (visual.Attribute(ModelColors) is { } flag)
        {
            if (!bool.TryParse(flag.Value, out bool useModel)) return null;
            if (useModel) return "model";
        }
        if (!TryChild(visual, "Color", out var color) || color == null) return null;
        var rgb = new float[3];
        for (int i = 0; i < Components.Length; i++)
        {
            if (!TryChild(color, Components[i], out var field)) return null;
            if (field == null) continue;
            if (!float.TryParse((string?)field.Attribute("DefaultValue"), NumberStyles.Float,
                CultureInfo.InvariantCulture, out rgb[i]) || !float.IsFinite(rgb[i]) || rgb[i] is < 0 or > 1) return null;
        }
        return IsModelColor(rgb) ? "model" : rgb;
    }

    private static float[]? ParseColor(JsonElement input, string path)
    {
        if (input.ValueKind == JsonValueKind.String && input.GetString() == "model") return null;
        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() != Components.Length)
            throw new McpException(Error + ": " + path);
        var rgb = input.EnumerateArray().Select(value =>
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double component) ||
                !double.IsFinite(component) || component is < 0 or > 1) throw new McpException(Error + ": " + path);
            float rounded = (float)component;
            return rounded < 0.001f ? 0f : rounded;
        }).ToArray();
        if (IsModelColor(rgb)) throw new McpException(Error + ": MM19 reserves RGB [0.6,0.6,0.6] for model colors");
        return rgb;
    }

    private static KinematicPalettes.Mode PaletteMode(XElement machine) =>
        (KinematicTemplateEditor.Type(machine), (string?)machine.Element("Group")?.Attribute("DefaultValue")) switch
        {
            ("SwissLathe2ChannelTemplate", _) => throw new McpException(Error + ": Swiss uses direct visual colors"),
            (_, "Robot") => KinematicPalettes.Mode.Robot,
            (_, "Milling") => KinematicPalettes.Mode.Milling,
            (_, "LatheMilling") => KinematicPalettes.Mode.LatheMilling,
            _ => throw new McpException(Error + ": unknown palette mode for the machine")
        };

    private static IEnumerable<(XElement Node, float[] Rgb)> PaletteColors(XElement schema, XElement[] candidates,
        KinematicPalettes.Palette palette)
    {
        if (palette.AssemblyMode == KinematicPalettes.Mode.Robot)
        {
            static bool FixedLink(XElement node) => KinematicTemplateEditor.Type(node) == "TMachineNode" ||
                (KinematicTemplateEditor.Type(node) == "TMachineAxis" && node.Element("AxisType") == null);
            if (candidates.Where(c => c.Parent == schema && KinematicCollisions.Id(c) == "RobotBase" &&
                FixedLink(c)).ToArray() is [var mounting])
            {
                // generate_robot_layout uses a serial Joint1..JointN chain and a fixed terminal flange.
                yield return (mounting, palette.First);
                var parent = mounting;
                for (int i = 1; i <= 125; i++)
                {
                    string key = "Joint" + i.ToString(CultureInfo.InvariantCulture);
                    if (candidates.Where(c => c.Parent == parent && KinematicCollisions.Id(c) == key &&
                        KinematicTemplateEditor.Type(c) == "TMachineAxis").ToArray() is not [var joint])
                        throw new McpException(Error + ": missing serial robot joint " + key);
                    yield return (joint, palette.RobotLink(i));
                    if (candidates.Where(c => c.Parent == joint && KinematicCollisions.Id(c) == "Flange" &&
                        FixedLink(c)).ToArray() is [var flange])
                    {
                        yield return (flange, palette.Last);
                        yield break;
                    }
                    parent = joint;
                }
                throw new McpException(Error + ": missing serial robot flange");
            }
            // Stock six-axis profiles can contain rails and tool attachments outside this chain.
            if (candidates.Where(candidate => KinematicCollisions.Id(candidate) == "RobotFrame" &&
                KinematicTemplateEditor.Type(candidate) == "TMachineNode").ToArray() is not [var frame])
                throw new McpException(Error + ": a palette requires an explicit six-axis RobotFrame");
            yield return (frame, palette.First);
            var node = frame;
            for (int i = 1; i <= 6; i++)
            {
                string id = "AxisA" + i.ToString(CultureInfo.InvariantCulture);
                if (candidates.Where(child => child.Parent == node && KinematicCollisions.Id(child) == id &&
                    KinematicTemplateEditor.Type(child) == "TMachineAxis").ToArray() is not [var axis] ||
                    !string.Equals((string?)axis.Element("AxisType")?.Attribute("DefaultValue"), "Rotary", StringComparison.OrdinalIgnoreCase))
                    throw new McpException(Error + ": missing six-axis robot joint " + id);
                yield return (axis, i == 6 ? palette.Last : palette.RobotLink(i));
                node = axis;
            }
            yield break;
        }

        yield return (schema, palette.First);
        int rotary = 0;
        foreach (var node in candidates.Where(element => element != schema && !element.AncestorsAndSelf().Any(part =>
            KinematicTemplateEditor.Type(part) is "TCaseNode" or "TMachineEquipmentBaseNode")))
        {
            string? type = KinematicTemplateEditor.Type(node);
            string? axisType = (string?)node.Element("AxisType")?.Attribute("DefaultValue");
            int linear = -1;
            if (type is "TToolAxisX" or "TToolAxisY" or "TToolAxisZ" ||
                string.Equals(axisType, "Linear", StringComparison.OrdinalIgnoreCase)) linear = LinearAxis(node, type);
            if (linear >= 0) yield return (node, palette.LinearAxes[linear]);
            else if (string.Equals(axisType, "Rotary", StringComparison.OrdinalIgnoreCase) && rotary < palette.AdditionalAxes.Length)
                yield return (node, palette.AdditionalAxes[rotary++]);
            else yield return (node, palette.Enclosure);
        }
    }

    private static int LinearAxis(XElement node, string? type)
    {
        if (!TryChild(node, "Direction", out var direction)) throw new McpException(Error + ": ambiguous axis direction");
        if (direction == null) return type switch { "TToolAxisX" => 0, "TToolAxisY" => 1, "TToolAxisZ" => 2, _ => -1 };
        var vector = new double[3];
        for (int i = 0; i < vector.Length; i++)
        {
            if (!TryChild(direction, "XYZ"[i].ToString(), out var coordinate) || coordinate != null &&
                (!double.TryParse((string?)coordinate.Attribute("DefaultValue"), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out vector[i]) || !double.IsFinite(vector[i])))
                throw new McpException(Error + ": palette requires a literal axis direction");
        }
        for (int axis = 0; axis < vector.Length; axis++)
        {
            double distance = 0;
            for (int i = 0; i < vector.Length; i++)
            {
                double component = i == axis ? Math.Abs(vector[i]) - 1 : vector[i];
                distance += component * component;
            }
            if (distance < 1e-10) return axis;
        }
        return -1;
    }

    private static bool IsModelColor(float[] color)
    {
        // The editor treats this sentinel RGB as the original material even if a Color element is present.
        double red = color[0] - 0.6f, green = color[1] - 0.6f, blue = color[2] - 0.6f;
        return (float)(red * red + green * green + blue * blue) < 9.9999994e-11f;
    }

    private static IEnumerable<XElement> SelectNodes(XElement schema, IReadOnlyCollection<XElement>? inherited,
        bool includeUntyped = false)
    {
        var known = inherited?.ToHashSet();
        return schema.DescendantsAndSelf().Where(node => node.Name.Namespace == XNamespace.None &&
            !node.AncestorsAndSelf().Any(e => e.Attribute("IsFloor") != null) &&
            (node == schema || known?.Contains(node) == true ||
             KinematicTemplateEditor.Type(node) is "TMachineNode" or "TMachineAxis" or "TToolAxisX" or "TToolAxisY"
                or "TToolAxisZ" or "TMachineEquipmentBaseNode" ||
             includeUntyped && KinematicTemplateEditor.Type(node) == null && node.Element("VisualProperties") != null));
    }

    private static string Path(XElement schema, XElement node) => string.Join('/', node.AncestorsAndSelf()
        .TakeWhile(parent => parent != schema.Parent).Reverse().Select(KinematicCollisions.Id));

    // MachineCore looks up Color and VisualProperties by their object names.
    private static bool TryChild(XElement parent, string name, out XElement? result)
    {
        var matches = parent.Elements().Where(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            KinematicCollisions.Id(e).Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        result = matches.Length == 1 && matches[0].Name == name && KinematicCollisions.Id(matches[0]) == name &&
            KinematicTemplateEditor.Type(matches[0]) == null
            ? matches[0] : null;
        return matches.Length == 0 || result != null;
    }
}
