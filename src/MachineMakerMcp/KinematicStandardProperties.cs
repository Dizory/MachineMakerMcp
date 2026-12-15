using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicStandardProperties
{
    private const string Error = "KINEMATIC_STANDARD_PROPERTIES";
    private const string ResourceError = "KINEMATIC_STANDARD_RESOURCE";
    private const int MaxResourceBytes = 4 * 1024 * 1024;

    private sealed record Rule(string Path, string Kind, double? Minimum = null, double? Maximum = null,
        bool MinimumExclusive = false);

    internal sealed record Property(string Path, string Kind, object? DefaultValue, string[]? AllowedValues,
        double? Minimum, double? Maximum, bool MinimumExclusive, string? DimensionKind);

    // Restrict this API to settings without references to other machine objects or a separate editor.
    private static readonly Rule[] MachineRules =
    [
        new("Priority", "integer"),
        new("UseFloorCS", "boolean"),
        new("SimulateToolChange", "boolean"),
        new("DefaultReordering", "enum"),
        new("ControlData.Singularities.Wrist", "number", Minimum: 0),
        new("ControlData.OriginParams.InitialNum", "integer"),
        new("ControlData.OriginParams.IncStep", "integer"),
        new("ControlData.OriginParams.CreateNewOriginForPart", "boolean"),
        new("ControlData.CorrectorParams.InitialNum", "integer"),
        new("ControlData.CorrectorParams.IncStep", "integer"),
        new("ControlData.RadiusCompensationParams.NormalApproach", "boolean"),
        new("ControlData.RadiusCompensationParams.SharpCorner", "number", Minimum: 0, Maximum: 180),
        new("ControlData.RotaryTrans.PolarAvailable", "boolean"),
        new("ControlData.RotaryTrans.CNCSupPolar", "boolean"),
        new("ControlData.RotaryTrans.CylindAvailable", "boolean"),
        new("ControlData.RotaryTrans.CNCSupCylind", "boolean"),
        new("ControlData.RotaryTrans.OldPPCompatibility", "boolean"),
        new("ControlData.RotaryTrans.TCPMAvailable", "boolean"),
        new("ControlData.RotaryTrans.TCPMDefault", "boolean"),
        new("ControlData.RotaryTrans.DisableTCPMifOverturn", "boolean"),
        new("ControlData.LocalCS.DefaultState", "enum"),
        new("ControlData.LocalCS.Enabled", "boolean"),
        new("ControlData.LocalCS.Auto", "boolean"),
        new("ControlData.LocalCS.IsSpatial", "boolean"),
        new("ControlData.LocalCS.MoveAutoLCSWithTable", "boolean"),
        new("ControlData.LocalCS.RotateAutoLCSWithTable", "boolean"),
        new("ControlData.LocalCS.AutoLCSRotationLaw", "enum"),
        new("ControlData.LocalCS.TurnAutoLCSRotationLaw", "enum"),
        new("ControlData.LocalCS.PositioningMode", "enum"),
        new("ControlData.LocalCS.RotatableWCS", "boolean"),
        new("ControlData.ToolFrameOutput.Format", "enum"),
        new("ControlData.ToolFrameOutput.SetMachineStateFlags", "boolean"),
        new("ControlData.ToolFrameOutput.SwapToolAndWorkpieceFrames", "boolean"),
        new("ControlData.ToolFrameOutput.SetContactNormal", "boolean"),
        new("ControlData.RedundantAxis", "enum"),
        new("ToolChange.ToolChangeTimeCalculationLaw.RapidTimeCalculationMethod", "enum"),
        new("Simulation.Simulation_Resolution", "enum"),
        new("Simulation.CheckSpindleDirection", "boolean"),
        new("ControlData.UseArc", "boolean"),
        new("ControlData.UseArcInXY", "boolean"),
        new("ControlData.UseArcInYZ", "boolean"),
        new("ControlData.UseArcInZX", "boolean"),
        new("ControlData.CirclesDivision", "enum"),
        new("ControlData.MinArcLength", "number", Minimum: 0),
        new("ControlData.MaxArcRadius", "number", Minimum: 0, MinimumExclusive: true),
        new("ControlData.SpatialArcs.Supported", "boolean"),
        new("ControlData.SpatialArcs.MinDistance", "number", Minimum: 0),
        new("ControlData.SpatialArcs.ReorientationMode", "enum"),
        new("ControlData.SpatialArcs.ConsiderMiddleOrient", "boolean"),
        new("Simulation.Simulation_Method", "enum"),
        new("Simulation.GougeDetectionTolerance", "number", Minimum: 0, MinimumExclusive: true),
        new("Simulation.RevBodySim", "boolean"),
        new("Simulation.ShowActivePartOnly", "boolean")
    ];

    private static readonly Rule[] VisualRules =
    [
        new("VisualProperties.Visible", "boolean"),
        new("VisualProperties.Metallic", "boolean"),
        new("VisualProperties.IsTransparent", "boolean"),
        new("VisualProperties.Transparence", "number", Minimum: 0, Maximum: 1),
        new("VisualProperties.DisplayMode", "enum")
    ];

    internal static Property[] Inspect(XElement stock) => Inspect(stock, ReadCollections(stock));

    internal static Property[] Inspect(XElement stock, IReadOnlyList<XElement> collections)
    {
        var types = collections.SelectMany(c => c.Elements("SCType"))
            .Where(e => Id(e) != null).ToLookup(e => Id(e)!, StringComparer.OrdinalIgnoreCase);
        var result = new List<Property>();
        var root = Resolve([stock]);
        AddRules(root, "", MachineRules);
        AddVisuals(Child(root, "Schema"), "Schema", 0);
        return result.ToArray();

        void AddRules(XElement[] context, string prefix, Rule[] rules)
        {
            foreach (var rule in rules)
            {
                var leaf = context;
                foreach (string part in rule.Path.Split('.')) leaf = Child(leaf, part);
                string? type = leaf.Select(Type).LastOrDefault(t => t != null);
                if (!string.Equals(type, rule.Kind switch
                    {
                        "number" => "Double", "integer" => "Integer", "enum" => "Enumerated", _ => "Boolean"
                    }, StringComparison.OrdinalIgnoreCase) ||
                    Flag(leaf, "ReadOnly", true) || Flag(leaf, "ViewOnly", true) || Flag(leaf, "Obsolete", true) ||
                    Flag(leaf, "Enabled", false) || Flag(leaf, "Visible", false) || Flag(leaf, "IsStructural", true)) continue;

                var choices = rule.Kind == "enum"
                    ? Names(leaf).Where(n => Child(leaf, n) is { Length: > 0 } choice &&
                        choice.Any(e => string.Equals(Type(e), "none", StringComparison.OrdinalIgnoreCase)) &&
                        !Flag(choice, "Visible", false) && !Flag(choice, "Enabled", false)).ToArray()
                    : null;
                if (choices is { Length: 0 }) continue;
                string? dimension = Attribute(leaf, "DimensionKind");
                result.Add(new Property(prefix + rule.Path, rule.Kind,
                    DefaultValue(rule.Kind, Attribute(leaf, "DefaultValue"), choices), choices,
                    rule.Minimum, rule.Maximum, rule.MinimumExclusive, dimension is "Linear" or "Angular" ? dimension : null));
            }
        }

        void AddVisuals(XElement[] node, string path, int depth)
        {
            if (depth > 128 || node.Length == 0) return;
            AddRules(node, path + ".", VisualRules);
            foreach (string name in Names(node))
            {
                var child = Child(node, name);
                if (child.Any(e => string.Equals(Type(e), "TMachineNode", StringComparison.OrdinalIgnoreCase)))
                    AddVisuals(child, path + "." + name, depth + 1);
            }
        }

        XElement[] Child(XElement[] parents, string name)
        {
            var layers = new List<XElement>();
            foreach (var parent in parents)
            {
                var matches = parent.Elements().Where(e => string.Equals(Id(e), name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length == 0) continue;
                if (matches is not [var match] || Id(match) != name) return [];
                layers.Add(match);
            }
            return Resolve(layers);
        }

        XElement[] Resolve(List<XElement> layers)
        {
            // A named override can supply a value while its declaration supplies the type.
            // The declaration's type and its ancestors can each add further child defaults.
            string? type = layers.Select(Type).FirstOrDefault(t => t != null);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (type != null && types.Contains(type))
            {
                if (!visited.Add(type) || types[type].ToArray() is not [var declaration]) return [];
                layers.Add(declaration);
                type = Type(declaration);
            }
            return layers.ToArray();
        }
    }

    internal static void Apply(XElement stock, XElement machine, JsonElement properties)
    {
        if (properties.ValueKind == JsonValueKind.Undefined) return;
        if (properties.ValueKind != JsonValueKind.Array) throw new McpException(Error);
        if (properties.GetArrayLength() == 0) return;
        Apply(machine, properties, Inspect(stock));
    }

    internal static void Apply(XElement machine, JsonElement properties, IReadOnlyCollection<Property> catalog)
    {
        if (properties.ValueKind != JsonValueKind.Array || properties.GetArrayLength() > catalog.Count)
            throw new McpException(Error);
        var known = catalog.ToDictionary(p => p.Path, StringComparer.Ordinal);
        var requests = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var request in properties.EnumerateArray())
        {
            var fields = KinematicTree.Fields(request, "properties", "path", "value");
            string path = KinematicTree.ReadText(fields["path"], "properties.path");
            if (!known.TryGetValue(path, out var property) || requests.ContainsKey(path))
                throw new McpException(Error);
            requests.Add(path, Format(property, fields["value"]));
        }

        foreach (var (path, value) in requests)
        {
            var parent = machine;
            foreach (string part in path.Split('.'))
            {
                var matches = parent.Elements().Where(e => string.Equals(Id(e), part, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length == 0)
                {
                    var added = new XElement(part);
                    parent.Add(added);
                    parent = added;
                }
                else if (matches is [var match] && Id(match) == part) parent = match;
                else throw new McpException(Error);
            }
            parent.SetAttributeValue("DefaultValue", value);
        }
    }

    private static string Format(Property property, JsonElement value)
    {
        switch (property.Kind)
        {
            case "boolean" when value.ValueKind == JsonValueKind.True: return "True";
            case "boolean" when value.ValueKind == JsonValueKind.False: return "False";
            case "integer" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int integer):
                return integer.ToString(CultureInfo.InvariantCulture);
            case "number" when value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) &&
                float.IsFinite((float)number) && (number == 0 || (float)number != 0) && number <= (property.Maximum ?? double.MaxValue) &&
                (property.MinimumExclusive ? number > property.Minimum.GetValueOrDefault() :
                    number >= (property.Minimum ?? double.MinValue)):
                return number.ToString("R", CultureInfo.InvariantCulture);
            case "enum" when value.ValueKind == JsonValueKind.String && value.GetString() is { } choice &&
                property.AllowedValues!.Contains(choice, StringComparer.Ordinal):
                return choice;
            default: throw new McpException(Error + ": " + property.Path);
        }
    }

    private static object? DefaultValue(string kind, string? value, string[]? choices) => kind switch
    {
        "boolean" when bool.TryParse(value, out bool flag) => flag,
        "integer" when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int integer) => integer,
        "number" when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) &&
            double.IsFinite(number) => number,
        "enum" when value != null && choices!.Contains(value, StringComparer.Ordinal) => value,
        _ => null
    };

    private static string[] Names(XElement[] layers) => layers.SelectMany(e => e.Elements())
        .Select(Id).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    private static bool Flag(XElement[] layers, string name, bool value) =>
        bool.TryParse(Attribute(layers, name), out bool flag) && flag == value;

    private static string? Attribute(XElement[] layers, string name) =>
        layers.Select(e => (string?)e.Attribute(name)).FirstOrDefault(value => value != null);

    private static string? Id(XElement e) => e.Name.Namespace == XNamespace.None &&
        (e.Name == "SCType" ? (string?)e.Attribute("ID") : e.Name.LocalName) is { } id && Identifier(id) ? id : null;

    private static string? Type(XElement e)
    {
        string? type = (string?)e.Attribute("Type");
        string? alternate = (string?)e.Attribute("type");
        if (type != null && alternate != null && !string.Equals(type, alternate, StringComparison.OrdinalIgnoreCase))
            throw new McpException(ResourceError);
        string? value = type ?? alternate;
        return value != null && Identifier(value) ? value : null;
    }

    private static bool Identifier(string text) => Regex.IsMatch(text, @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z");

    private static XElement[] ReadCollections(XElement stock)
    {
        try
        {
            string? cam = Environment.GetEnvironmentVariable("MM_CAM_EXE");
            if (string.IsNullOrWhiteSpace(cam) || !Path.IsPathFullyQualified(cam) ||
                Path.GetFullPath(cam).StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(cam) ||
                !Path.GetFileName(cam).Equals("sc.exe", StringComparison.OrdinalIgnoreCase) ||
                Directory.GetParent(cam)?.Parent is not { } root)
                throw new McpException("KINEMATIC_STANDARD_CAM_REQUIRED");
            if (stock.Parent is not { } collection || collection.Name != "SCCollection")
                throw new McpException(ResourceError);
            var machineTypes = Read("MachineTypes.xml");
            return Id(stock) == "SwissLathe2ChannelTemplate"
                ? [collection, machineTypes, Read("AbstractMachine.xml")]
                : [collection, machineTypes];

            XElement Read(string name)
            {
                using var stream = File.OpenRead(Path.Combine(root.FullName, "Supplement", "Machines", name));
                if (stream.Length is < 1 or > MaxResourceBytes) throw new McpException(ResourceError);
                var bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                if (stream.ReadByte() != -1) throw new McpException(ResourceError);
                if (OsdTools.LoadDraftXml(bytes).Root is not { } documentRoot || documentRoot.Name != "SCCollection")
                    throw new McpException(ResourceError);
                return documentRoot;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            throw new McpException(ResourceError);
        }
    }
}
