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

    private const int MaxDepth = 128;
    private const int MaxMembers = 20_000;

    private sealed record Bounds(double Minimum, double? Maximum = null, bool MinimumExclusive = false);
    private sealed record Member(XElement[] Layers, string[] Types, string Kind);

    internal sealed record Property(string Path, string Kind, object? DefaultValue, string[]? AllowedValues,
        double? Minimum, double? Maximum, bool MinimumExclusive, string? DimensionKind)
    {
        public string[]? TypeChain { get; init; }
        public string[]? ReadOnlyReasons { get; init; }
        public Dictionary<string, string>? Editor { get; init; }
        public string? DeclaredDefault { get; init; }
        public string? InchDeclaredDefault { get; init; }
        public string[]? DeclaredValues { get; init; }
        public string? EditTool { get; init; }
    }

    // These branches have their own editors or carry machine identity, dimensions, and control logic.
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SCType", "SCCollection", "SCInclude", "SCArray", "SCNameSpace", "ID", "Name", "GUID", "Group",
        "Comment", "Caption", "Type", "Version", "Image", "Icon", "ImageFile", "SPPFile", "ToolChangeMachineState", "Schema",
        "MachineStateParameters", "MachineDimensions", "SubMachines", "SubMachinesList", "CollisionPairs",
        "Leads", "Origin", "Matrix", "VisMatrix", "SystemSettings", "MachineOperationsList",
        "RapidLevel", "UpperWorkLevel", "LowerWorkLevel", "UpperGuideLevel", "LowerGuideLevel",
        "IsParallelJoints23", "IsConnected34Joints", "IsConnected46Joints", "IsConnected56Joints", "Joint3LimitUpdateMode", "MoveWCSwithRobotBase"
    };

    private static readonly Dictionary<string, Bounds> NumberBounds = new(StringComparer.Ordinal)
    {
        ["ControlData.Singularities.Wrist"] = new(0),
        ["ControlData.RadiusCompensationParams.SharpCorner"] = new(0, 180),
        ["ControlData.MinArcLength"] = new(0),
        ["ControlData.MaxArcRadius"] = new(0, MinimumExclusive: true),
        ["ControlData.SpatialArcs.MinDistance"] = new(0),
        ["Coolants.Coolant1.SwitchTime"] = new(0),
        ["Simulation.GougeDetectionTolerance"] = new(0, MinimumExclusive: true),
        ["VisualProperties.Transparence"] = new(0, 1)
    };

    private static readonly string[] LockedFlags = ["ReadOnly", "ViewOnly", "Obsolete", "IsStructural", "AllowRedeclare"];
    private static readonly string[] CustomEditors = ["BtnPresenter", "VisPresenter", "EnumPresenter", "CustomDialogID", "Filter", "CollectionKeyField"];

    internal static Property[] Inspect(XElement stock) => Inspect(stock, ReadCollections(stock));

    internal static Property[] InspectMetadata(XElement stock) => Inspect(stock, ReadCollections(stock), includeMetadata: true);

    internal static Property[] Inspect(XElement stock, IReadOnlyList<XElement> collections, bool includeMetadata = false)
    {
        var declarations = collections.SelectMany(c => c.Elements("SCType"))
            .Where(e => Id(e) != null).ToLookup(e => Id(e)!, StringComparer.OrdinalIgnoreCase);
        var result = new List<Property>();
        var active = new HashSet<XElement>();
        int visited = 0;
        if (Resolve([stock]) is { Kind: "COMPLEXTYPE" } root)
        {
            // A disabled stock class is still a valid base for a new enabled machine.
            Visit(root, "", 0, schemaNodes: false);
            if (Child(root, "Schema") is { } schema && Editable(schema) &&
                schema.Types.Contains("TMachineNode", StringComparer.OrdinalIgnoreCase))
                Visit(schema, "Schema", 1, schemaNodes: true);
        }
        return result.ToArray();

        void Visit(Member container, string path, int depth, bool schemaNodes)
        {
            if (!active.Add(container.Layers[0])) return;
            if (depth > MaxDepth || ++visited > MaxMembers) throw new McpException(ResourceError);
            foreach (string name in Names(container))
            {
                if (ReservedNames.Contains(name) || Child(container, name) is not { } member) continue;
                string childPath = path.Length == 0 ? name : path + "." + name;
                if (!Editable(member))
                {
                    if (includeMetadata && !schemaNodes)
                        result.Add(Metadata(member, childPath, null, ["protected"]));
                    continue;
                }
                if (schemaNodes)
                {
                    // Axis, holder, and transform values go through the specialized editing commands.
                    if (member.Types.Contains("TMachineNode", StringComparer.OrdinalIgnoreCase))
                        Visit(member, childPath, depth + 1, schemaNodes: true);
                    else if (name == "VisualProperties" && member.Kind == "COMPLEXTYPE")
                        Visit(member, childPath, depth + 1, schemaNodes: false);
                    continue;
                }
                if (member.Kind == "COMPLEXTYPE")
                {
                    if (!member.Types.Contains("TMachineNode", StringComparer.OrdinalIgnoreCase) &&
                        Attribute(member, "DefaultValue") == null && Attribute(member, "InchDefaultValue") == null)
                        Visit(member, childPath, depth + 1, schemaNodes: false);
                    continue;
                }
                var property = ReadProperty(member, childPath);
                if (includeMetadata)
                    result.Add(Metadata(member, childPath, property, property == null ? ["unsupportedValue"] : null));
                else if (property != null)
                    result.Add(property);
            }
            active.Remove(container.Layers[0]);
        }

        Property Metadata(Member member, string path, Property? property, string[]? reasons)
        {
            var editors = CustomEditors.Select(key => (Key: key, Value: Attribute(member, key)))
                .Where(entry => entry.Value != null).ToDictionary(entry => entry.Key, entry => entry.Value!);
            return (property ?? new Property(path, member.Kind.ToLowerInvariant(), null, null, null, null, false,
                Attribute(member, "DimensionKind"))) with
            {
                TypeChain = member.Types,
                ReadOnlyReasons = reasons,
                Editor = editors.Count == 0 ? null : editors,
                EditTool = OsdTools.HasPropertyEditorRoute(path, editors) ? "apply_machine_property_editors" : null,
                DeclaredDefault = Attribute(member, "DefaultValueExpression") ?? Attribute(member, "DefaultValue"),
                InchDeclaredDefault = Attribute(member, "InchDefaultValue"),
                DeclaredValues = member.Kind == "ENUMERATED"
                    ? Names(member).Where(name => Child(member, name)?.Kind == "NONE").ToArray() : null
            };
        }

        Property? ReadProperty(Member member, string path)
        {
            string? kind = member.Kind switch
            {
                "BOOLEAN" => "boolean", "INTEGER" => "integer", "DOUBLE" => "number", "ENUMERATED" => "enum", _ => null
            };
            if (kind == null || Locked(member, "IsDynamic")) return null;
            var options = kind == "enum"
                ? Names(member).Select(name => (Name: name, Option: Child(member, name)))
                    .Where(x => x.Option is { Kind: "NONE" } option && option.Layers.All(e => !e.HasElements) &&
                        Attribute(option, "DefaultValue") == null && Attribute(option, "InchDefaultValue") == null).ToArray()
                : null;
            var choices = options?.Where(x => Editable(x.Option!)).Select(x => x.Name).ToArray();
            var declaredChoices = options?.Select(x => x.Name).ToArray();
            if (choices is { Length: 0 } || (kind != "enum" && member.Layers.Any(e => e.HasElements))) return null;
            string? raw = Attribute(member, "DefaultValue");
            string? inch = Attribute(member, "InchDefaultValue");
            // A literal enum default may be an unavailable choice. An expression cannot be a setting.
            if ((raw != null && DefaultValue(kind, raw, declaredChoices) == null) ||
                (inch != null && DefaultValue(kind, inch, declaredChoices) == null))
                return null;
            string? dimension = Attribute(member, "DimensionKind");
            string boundsPath = path.StartsWith("Schema.", StringComparison.Ordinal) &&
                path.EndsWith(".VisualProperties.Transparence", StringComparison.Ordinal)
                ? "VisualProperties.Transparence" : path;
            var bounds = NumberBounds.GetValueOrDefault(boundsPath);
            return new Property(path, kind, DefaultValue(kind, raw, choices), choices, bounds?.Minimum, bounds?.Maximum,
                bounds?.MinimumExclusive ?? false, dimension is "Linear" or "Angular" ? dimension : null);
        }

        Member? Child(Member parent, string name)
        {
            var layers = new List<XElement>();
            foreach (var layer in parent.Layers)
            {
                var matches = layer.Elements().Where(e => string.Equals(Id(e), name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length == 0) continue;
                if (matches is not [var match] || Id(match) != name) return null;
                layers.Add(match);
            }
            return layers.Count == 0 ? null : Resolve(layers);
        }

        Member? Resolve(List<XElement> layers)
        {
            var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // An untyped override inherits its declaration. Conflicting explicit types are ambiguous.
            var declared = layers.Select(Type).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (declared.Length != 1) return null;
            string? type = declared[0];
            var chain = new List<string>();
            while (type != null)
            {
                if (chain.Count >= MaxDepth || !types.Add(type)) return null;
                chain.Add(type);
                string kind = type.ToUpperInvariant();
                if (kind is "COMPLEXTYPE" or "BOOLEAN" or "INTEGER" or "DOUBLE" or "ENUMERATED" or "NONE" or "FILENAME" or "STRING")
                    return declarations.Contains(type) ? null : new Member(layers.ToArray(), chain.ToArray(), kind);
                if (declarations[type].ToArray() is not [var declaration]) return null;
                layers.Add(declaration);
                type = Type(declaration);
            }
            return null;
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
        var paths = new List<string>();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var formulas = new Dictionary<string, KinematicPropertyFormula>(StringComparer.Ordinal);
        foreach (var request in properties.EnumerateArray())
        {
            var fields = KinematicTree.Fields(request, "properties", "path", "value");
            string path = KinematicTree.ReadText(fields["path"], "properties.path");
            var value = fields["value"];
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("members", out _))
            {
                if (known.ContainsKey(path)) throw new McpException(Error + ": expected a group path " + path);
                var group = KinematicTree.Fields(value, "properties.group", "members")["members"];
                if (group.ValueKind != JsonValueKind.Object || !group.EnumerateObject().Any())
                    throw new McpException(Error + ": expected nonempty group " + path);
                foreach (var member in group.EnumerateObject())
                {
                    if (!Identifier(member.Name)) throw new McpException(Error + ": invalid group member");
                    Add(path + "." + member.Name, member.Value);
                }
            }
            else Add(path, value);
        }

        void Add(string path, JsonElement value)
        {
            if (!known.TryGetValue(path, out var property) || values.ContainsKey(path) || formulas.ContainsKey(path))
                throw new McpException(Error);
            paths.Add(path);
            if (property.Kind == "enum" && value.ValueKind == JsonValueKind.Object)
                value = KinematicTree.Fields(value, "properties.enum", "id")["id"];
            if (value.ValueKind == JsonValueKind.Object)
                formulas.Add(path, KinematicPropertyFormula.Parse(property, value));
            else
                values.Add(path, Format(property, value));
        }

        if (paths.Count == 0) return;
        foreach (string path in KinematicPropertyDependencies.Order(formulas))
            values.Add(path, formulas[path].Format(ReadNumericReference));

        var updated = new XElement(machine);
        foreach (string path in paths)
        {
            var parent = FindMember(updated, path, create: true)!;
            parent.SetAttributeValue("DefaultValue", values[path]);
        }
        machine.ReplaceNodes(updated.Nodes());

        double? ReadNumericReference(string reference, bool readUpdated)
        {
            if (!known.TryGetValue(reference, out var property) || property.Kind is not ("integer" or "number"))
                return null;
            if (readUpdated && values.TryGetValue(reference, out string? prepared))
                return NumericValue(DefaultValue(property.Kind, prepared, null));

            var member = FindMember(machine, reference, create: false);
            var value = member?.Attribute("DefaultValue") is { } literal
                ? DefaultValue(property.Kind, literal.Value, null)
                : property.DefaultValue;
            return NumericValue(value);
        }

        static double? NumericValue(object? value) => value switch
        {
            int integer => integer,
            double number when double.IsFinite(number) => number,
            _ => null
        };
    }

    private static XElement? FindMember(XElement parent, string path, bool create)
    {
        foreach (string part in path.Split('.'))
        {
            var matches = parent.Elements().Where(e => string.Equals(Id(e), part, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches is [var match] && Id(match) == part) parent = match;
            else if (matches.Length != 0) throw new McpException(Error + ": " + path + ": ambiguous XML member");
            else if (!create) return null;
            else
            {
                var added = new XElement(part);
                parent.Add(added);
                parent = added;
            }
        }
        if (parent.HasElements || !string.IsNullOrWhiteSpace(parent.Value) || parent.Attribute("DefaultValueExpression") != null)
            throw new McpException(Error + ": " + path + ": expected a literal property");
        if (parent.Attributes().Any(a => a.Name != "DefaultValue" &&
            a.Name.LocalName.Equals("DefaultValue", StringComparison.OrdinalIgnoreCase)))
            throw new McpException(Error + ": " + path + ": ambiguous DefaultValue attribute");
        return parent;
    }

    internal static bool IsValidNumber(Property property, double number) =>
        float.IsFinite((float)number) && (number == 0 || (float)number != 0) &&
        number <= (property.Maximum ?? double.MaxValue) &&
        (property.MinimumExclusive ? number > property.Minimum.GetValueOrDefault() :
            number >= (property.Minimum ?? double.MinValue));

    private static string Format(Property property, JsonElement value)
    {
        switch (property.Kind)
        {
            case "boolean" when value.ValueKind == JsonValueKind.True: return "True";
            case "boolean" when value.ValueKind == JsonValueKind.False: return "False";
            case "integer" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int integer):
                return integer.ToString(CultureInfo.InvariantCulture);
            case "number" when value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) &&
                IsValidNumber(property, number):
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

    private static string[] Names(Member member) => member.Layers.SelectMany(e => e.Elements())
        .Select(Id).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    private static bool Editable(Member member) =>
        !LockedFlags.Any(name => Locked(member, name)) &&
        !CustomEditors.Any(name => Attribute(member, name) != null) &&
        (Attribute(member, "Enabled") is not { } enabled || (bool.TryParse(enabled, out bool on) && on)) &&
        (!bool.TryParse(Attribute(member, "Visible"), out bool visible) || visible) &&
        member.Layers.All(e => e.Nodes().All(n => n is XElement or XComment || n is XText t &&
            string.IsNullOrWhiteSpace(t.Value)));

    private static bool Locked(Member member, string name) => member.Layers.Any(layer =>
        Attribute(layer, name) is { } value && (!bool.TryParse(value, out bool flag) || flag));

    private static string? Attribute(Member member, string name) =>
        member.Layers.Select(e => Attribute(e, name)).FirstOrDefault(value => value != null);

    private static string? Attribute(XElement e, string name)
    {
        var attributes = e.Attributes().Where(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (attributes.Length == 0) return null;
        if (attributes is not [var attribute] || attribute.Name.Namespace != XNamespace.None)
            throw new McpException(ResourceError);
        return attribute.Value;
    }

    private static string? Id(XElement e) => e.Name.Namespace == XNamespace.None &&
        (e.Name == "SCType" ? (string?)e.Attribute("ID") : e.Name.LocalName) is { } id && Identifier(id) ? id : null;

    private static string? Type(XElement e)
    {
        string? value = Attribute(e, "Type");
        if (value != null && !Identifier(value)) throw new McpException(ResourceError);
        return value;
    }

    private static bool Identifier(string text) => Regex.IsMatch(text, @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z");

    private static XElement[] ReadCollections(XElement stock)
    {
        try
        {
            string library = MachineLibrary.PathToTemplates();
            if (stock.Parent is not { } collection || collection.Name != "SCCollection")
                throw new McpException(ResourceError);
            var machineTypes = Read("MachineTypes.xml");
            return Id(stock) == "SwissLathe2ChannelTemplate"
                ? [collection, machineTypes, Read("AbstractMachine.xml")]
                : [collection, machineTypes];

            XElement Read(string name)
            {
                using var stream = File.OpenRead(Path.Combine(library, name));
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
