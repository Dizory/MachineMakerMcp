using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed record KinematicTree(string Name, string Group, KinematicNode[] Nodes)
{
    private static readonly HashSet<string> ReservedIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "Schema", "GUID", "Name", "Image", "Group", "Developer", "MachineMakerVersion",
        "MachineStateParameters", "Simulation", "ControlData", "CADFiles", "Submachines",
        "Images", "Preview", "Preview.bmp", "assembly.mm.json", "pair.mm.json",
        "MechanismFamily", "MechanismType", "MechanismGuid", "MechanismParameters", "MechanismBrand",
        "AxisType", "ParameterName", "Channel", "Matrix", "ImageFile", "Direction", "VisualProperties", "Scale"
    };

    internal static KinematicTree Parse(JsonElement definition, bool diagnoseMillingScale = false)
    {
        const string context = "definition";
        var fields = Fields(definition, context, "name", "group", "nodes", "submachines", "machineDimensions", "collisionPairs",
            "toolChange", "equipment", "floorCS", "assembly", "leads", "drawingDimensions", "visual", "latheConnectors", "machineSettings");
        var dimensions = KinematicDimensions.Parse(definition);
        string name = ReadText(fields["name"], context + ".name");
        string group = ReadText(fields["group"], context + ".group", "Milling");
        if (group is not ("Milling" or "Turning" or "MillTurn" or "Swiss" or "Robot" or "WireEDM"))
            throw Error(context + ".group", "expected Milling, Turning, MillTurn, Swiss, Robot or WireEDM");

        JsonElement nodes = fields["nodes"];
        if (nodes.ValueKind != JsonValueKind.Array)
            throw Error(context + ".nodes", "expected an array");

        var byId = new Dictionary<string, KinematicNode>(StringComparer.OrdinalIgnoreCase);
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inputOrder = new List<KinematicNode>();
        foreach (var item in nodes.EnumerateArray())
        {
            var node = ParseNode(item, $"definition.nodes[{inputOrder.Count}]", dimensions, group == "Robot", diagnoseMillingScale && group == "Milling");
            if (!byId.TryAdd(node.Id, node))
                throw Error(node.Id, "duplicate node ID");
            if (node.Address is not null && !addresses.Add(node.Address))
                throw Error(node.Id + ".address", "duplicate axis address");
            if (node.Drive?.OutputAddress is { } output)
            {
                if (!Regex.IsMatch(output, @"\A[A-Za-z][A-Za-z0-9_]*\z") || !addresses.Add(output))
                    throw Error(node.Id + ".drive.outputAddress", "invalid or duplicate output address");
                CheckId(node.Id + "Pos", node.Id);
                if (!parameters.Add(node.Id + "Pos")) throw Error(node.Id, "duplicate output parameter");
            }
            if (node.ParameterId != null && !parameters.Add(node.ParameterId))
                throw Error(node.Id + ".parameterId", "duplicate axis parameter");
            inputOrder.Add(node);
        }

        if (!byId.ContainsKey("Base"))
            throw Error(context + ".nodes", "missing root node Base");

        var ordered = KinematicDrive.Resolve(ParentFirst(inputOrder, byId), byId);
        byId = ordered.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var depths = new Dictionary<string, int>();
        foreach (var node in ordered)
        {
            if (node.VisibleWithTool != null &&
                (!byId.TryGetValue(node.VisibleWithTool, out var socket) || socket.Id != node.VisibleWithTool || socket.Kind != "tool"))
                throw Error(node.Id + ".visibleWithTool", "expected a tool holder ID");
            if (node.ToolAxis is { } toolAxis && (!byId.TryGetValue(toolAxis, out var owner) ||
                owner.Id != toolAxis || owner.Kind is "tool" or "workpiece"))
                throw Error(node.Id + ".toolAxis", "expected a base or axis node ID");
            if (node.ToolAxisValue is { } index &&
                (node.ToolAxis == null || byId[node.ToolAxis] is not { Address: not null } axis ||
                 index < axis.Min || index > axis.Max || (axis.Stations != null && !double.IsInteger(index))))
                throw Error(node.Id + ".toolAxisValue", "expected a valid position of toolAxis");
            foreach (var (key, reference) in node.FeedAxes)
                if (!byId.TryGetValue(reference, out var feed) || feed.Id != reference || feed.Kind != "linear" || feed.Drive != null)
                    throw Error(node.Id + "." + key, "expected a linear axis ID");
            if (node.Parent is { } parent && byId[parent].Kind is ("tool" or "workpiece"))
                throw Error(node.Id, "holders must be leaf nodes");
            if (node.Kind == "workpiece" && byId.ContainsKey(node.Id + "WorkpieceWrapper"))
                throw Error(node.Id, "workpiece wrapper ID is already in use");
            if (node.OriginExpressions != null && node.Parent is { } parentId &&
                byId[parentId] is { Kind: "rotary", Direction: not [0, 0, 1] } && byId.ContainsKey(node.Id + "OriginFrame"))
                throw Error(node.Id, "origin frame ID is already in use");
            if (node.SpindleAxis is { } spindle)
            {
                if (!byId.TryGetValue(spindle, out var rotary) || rotary.Kind != "rotary" || rotary.Id != spindle || rotary.Drive != null)
                    throw Error(node.Id + ".spindleAxis", "expected a rotary node ID");
                var ancestor = node.Parent;
                while (ancestor != null && ancestor != spindle) ancestor = byId[ancestor].Parent;
                if (ancestor == null && !node.ExternalSpindle)
                    throw Error(node.Id + ".spindleAxis", "spindle must be an ancestor of the holder");
            }
            depths[node.Id] = node.Parent is null ? 0 : depths[node.Parent] + 1;
            if (depths[node.Id] > 128)
                throw Error(node.Id, "maximum tree depth is 128");
        }
        var result = new KinematicTree(name, group, ordered) { Dimensions = dimensions };
        result.Equipment = KinematicEquipment.Parse(result, definition);
        return result;
    }

    internal IReadOnlyDictionary<string,double> Dimensions { get; init; } = new Dictionary<string,double>();
    internal KinematicEquipment Equipment { get; private set; } = new();
    internal bool NativeSwiss { get; init; }

    internal static KinematicTree ForPreview(JsonElement definition) => ForPreview(definition, out _);

    internal static KinematicTree ForCollision(JsonElement definition, out System.Xml.Linq.XDocument xml,
        out Dictionary<string, double[]> normalization, out bool usesXmlApproximation)
    {
        var authored = ForPreview(definition, out xml);
        // The draft normalizes OSD geometry in its authored reference pose, then
        // moves it with the exported links. Keep external followers on their law.
        var motion = KinematicDriveExport.Expand(authored, approximationsOnly: true);
        normalization = authored.NativeSwiss ? new() : KinematicDriveExport.ImageTransforms(authored, motion);
        usesXmlApproximation = !ReferenceEquals(motion, authored);
        if (usesXmlApproximation && motion.Nodes.Length > 512)
            throw new McpException("KINEMATIC_PATH_INPUT: over 512 nodes including harmonic links");
        return motion;
    }

    internal static KinematicTree ForPreview(JsonElement definition, out System.Xml.Linq.XDocument xml)
    {
        if (definition.ValueKind == JsonValueKind.Object && definition.TryGetProperty("template", out _))
            throw new McpException("KINEMATIC_TEMPLATE_PREVIEW_UNAVAILABLE");
        if (definition.ValueKind == JsonValueKind.Object && definition.TryGetProperty("swiss", out _))
        {
            xml = KinematicSwiss.Build(definition, "Preview", Guid.Empty, out var axes).Doc;
            return axes;
        }
        var tree = Parse(definition);
        xml = KinematicXml.Build(tree, definition, "Preview", Guid.Empty, previewOnly: true);
        return tree;
    }

    private static KinematicNode[] ParentFirst(List<KinematicNode> inputOrder,
        Dictionary<string, KinematicNode> byId)
    {
        var ordered = new List<KinematicNode>(inputOrder.Count);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in inputOrder)
        {
            var path = new Stack<KinematicNode>();
            var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var current = node;
            while (!visited.Contains(current.Id))
            {
                if (!ancestors.Add(current.Id))
                    throw Error(current.Id + ".parent", "cycle in the kinematic tree");

                var parent = current.Parent;
                if (parent is null)
                {
                    path.Push(current);
                    break;
                }

                if (!byId.TryGetValue(parent, out var parentNode))
                    throw Error(current.Id + ".parent", $"unknown parent '{parent}'");

                path.Push(current with { Parent = parentNode.Id });
                current = parentNode;
            }

            while (path.TryPop(out var ancestor))
            {
                ordered.Add(ancestor);
                visited.Add(ancestor.Id);
            }
        }

        return ordered.ToArray();
    }

    private static KinematicNode ParseNode(JsonElement input, string context, IReadOnlyDictionary<string,double> dimensions, bool robot, bool diagnoseMillingScale)
    {
        var fields = Fields(input, context, "id", "parent", "kind", "origin", "originOffset", "direction",
            "address", "min", "max", "home", "design", "control", "channel", "number", "image",
            "spindleAxis", "holderType", "rotation", "toolType", "applications", "visibleWithTool", "increment", "hasBrake",
            "holderClass", "toolAxis", "externalSpindle", "scale", "parameterId", "unlimited",
            "stations", "toolAxisValue", "xAxis", "yAxis", "zAxis", "priority", "order", "rapidFeed",
            "multiToolBlock", "toolBlock", "clampId",
            "defaultClampId", "inverseRotationDirection", "supportShortestPathRotation", "drive");
        string id = ReadText(fields["id"], context + ".id");
        CheckId(id, context + ".id");
        context += $" ({id})";

        string kind = ReadText(fields["kind"], context + ".kind");
        if (kind is not ("base" or "fixed" or "linear" or "rotary" or "tool" or "workpiece"))
            throw Error(context + ".kind", "expected base, fixed, linear, rotary, tool or workpiece");

        string? parent = fields["parent"].ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? null : ReadText(fields["parent"], context + ".parent");
        if (id.Equals("Base", StringComparison.OrdinalIgnoreCase) || kind == "base")
        {
            if (id != "Base" || kind != "base" || parent is not null)
                throw Error(context, "the only root must have ID Base, kind base and no parent");
        }
        else if (parent is null)
            throw Error(context + ".parent", "a parent is required");

        bool axis = kind is "linear" or "rotary";
        bool holder = kind is "tool" or "workpiece";
        foreach (var (key, value) in fields)
        {
            if (value.ValueKind == JsonValueKind.Undefined) continue;
            if (key switch
            {
                "direction" or "address" or "min" or "max" or "home" or "design" or "control"
                    or "increment" or "hasBrake" or "scale" or "parameterId" or "priority" or "order" or "rapidFeed" or "drive" => !axis,
                "unlimited" or "stations" or "supportShortestPathRotation" => kind != "rotary",
                "multiToolBlock" or "toolBlock" => kind != "fixed",
                "clampId" => !axis || fields["drive"].ValueKind != JsonValueKind.Undefined,
                "applications" or "toolType" or "holderClass" or "toolAxis" or "toolAxisValue" or "xAxis" or "yAxis" or "zAxis" => kind != "tool",
                "externalSpindle" => kind != "workpiece",
                "number" or "spindleAxis" or "holderType" or "defaultClampId" or "inverseRotationDirection" => !holder,
                "rotation" => !holder && kind != "fixed",
                "image" or "visibleWithTool" => holder,
                "channel" => !axis && !holder,
                _ => false
            }) throw Error(context + "." + key, "field does not apply to " + kind);
        }
        var originValue = fields["origin"];
        string?[]? expressions = null;
        double[] origin;
        if (kind != "base" && originValue.ValueKind == JsonValueKind.Array && originValue.GetArrayLength() == 3 &&
            originValue.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String))
        {
            expressions = new string?[3];
            origin = new double[3];
            for (int j = 0; j < 3; j++)
                origin[j] = originValue[j].ValueKind == JsonValueKind.String
                    ? KinematicDimensions.Evaluate(expressions[j] = originValue[j].GetString()!, dimensions)
                    : Real(originValue[j], context + ".origin");
        }
        else origin = Vector(originValue, context + ".origin", [0, 0, 0]);
        var originOffset = fields["originOffset"].ValueKind == JsonValueKind.Undefined ? null :
            Vector(fields["originOffset"], context + ".originOffset", [0, 0, 0]);
        if (originOffset != null)
        {
            if (expressions == null)
                throw Error(context + ".originOffset", "requires a parametric origin");
            for (int i = 0; i < 3; i++)
            {
                origin[i] += originOffset[i];
                if (!float.IsFinite((float)origin[i]))
                    throw Error(context + ".originOffset", "effective origin exceeds the XML range");
            }
        }
        if (kind == "base" && origin.Any(v => v != 0))
            throw Error(context + ".origin", "use a fixed child for a base offset");
        var direction = Vector(fields["direction"], context + ".direction", axis ? null : [0, 0, 1]);
        Normalize(direction, context + ".direction");

        var drive = KinematicDrive.Parse(fields["drive"], fields, context);
        string? address = axis && drive == null ? ReadText(fields["address"], context + ".address") : null;
        if (address != null && !Regex.IsMatch(address, @"\A[A-Za-z][A-Za-z0-9_]*\z"))
            throw Error(context + ".address", "expected an axis address such as X1 or B");
        bool Flag(string key) => fields[key].ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.False => false,
            JsonValueKind.True => true,
            _ => throw Error(context + "." + key, "expected a Boolean")
        };
        bool unlimited = Flag("unlimited");
        bool Has(string key) => fields[key].ValueKind != JsonValueKind.Undefined;
        int? stations = Has("stations") ? Integer(fields["stations"], context + ".stations", null, 2) : null;
        if (stations != null && (unlimited || Has("min") || Has("max")))
            throw Error(context + ".stations", "station indices run from 0 to stations - 1, omit min/max and unlimited");
        if (unlimited && (fields["min"].ValueKind != JsonValueKind.Undefined || fields["max"].ValueKind != JsonValueKind.Undefined))
            throw Error(context + ".unlimited", "omit min and max for unlimited rotary motion");
        double min = unlimited ? -float.MaxValue : Real(fields["min"], context + ".min", axis && stations == null ? null : 0);
        double max = unlimited ? float.MaxValue : Real(fields["max"], context + ".max", axis ? stations - 1 : 0);
        double home = Real(fields["home"], context + ".home", 0);
        double design = Real(fields["design"], context + ".design", 0);
        if (axis && new[] { min, max, home, design }.Any(v => !float.IsFinite((float)v)))
            throw Error(context, "axis values exceed the MachineCore range");
        if (min > max)
            throw Error(context + ".min", "must be less than or equal to max");
        if (drive == null && (home < min || home > max))
            throw Error(context + ".home", "outside [min, max]");
        // DesignTimeValue locates CAD geometry. It need not be a reachable operating pose.
        double scale = Real(fields["scale"], context + ".scale", 1);
        if (robot && kind == "rotary" && stations == null && drive == null)
        {
            if ((float)scale == 0 || !float.IsFinite((float)scale))
                throw Error(context + ".scale", "expected a nonzero robot joint ratio within the MachineCore range");
        }
        else if (scale is not (1 or -1) &&
            (!diagnoseMillingScale || kind != "linear" || (float)scale == 0 || !float.IsFinite((float)scale)))
            throw Error(context + ".scale", "expected 1 or -1");
        string? parameterId = axis && drive == null ? ReadText(fields["parameterId"], context + ".parameterId", id + "Pos") : null;
        if (parameterId != null) CheckId(parameterId, context + ".parameterId");
        bool external = Flag("externalSpindle");
        if (external && fields["spindleAxis"].ValueKind == JsonValueKind.Undefined)
            throw Error(context + ".externalSpindle", "missing spindleAxis");
        string holderClass = ReadText(fields["holderClass"], context + ".holderClass", "TToolHolderNode");
        if (holderClass is not ("TToolHolderNode" or "TLatheCutterHolder" or "TMillToolHolder"))
            throw Error(context + ".holderClass", "unknown tool holder class");
        if (holderClass == "TLatheCutterHolder" && fields["toolType"].ValueKind != JsonValueKind.Undefined &&
            ReadText(fields["toolType"],context + ".toolType") != "LatheCutter")
            throw Error(context + ".toolType", "expected LatheCutter");

        string control = ReadText(fields["control"], context + ".control", "CNC");
        if (control is not ("CNC" or "Manual" or "Indexed"))
            throw Error(context + ".control", "expected CNC, Manual or Indexed");
        double? increment = fields["increment"].ValueKind == JsonValueKind.Undefined ? null :
            Real(fields["increment"], context + ".increment", null);
        if (increment is <= 0)
            throw Error(context + ".increment", "expected a positive increment");
        bool hasBrake = fields["hasBrake"].ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.False => false,
            JsonValueKind.True => true,
            _ => throw Error(context + ".hasBrake", "expected a Boolean")
        };
        string? toolType = fields["toolType"].ValueKind == JsonValueKind.Undefined ? null :
            ReadText(fields["toolType"], context + ".toolType");
        if (toolType is not (null or "MillTool" or "LatheCutter" or "Both"))
            throw Error(context + ".toolType", "expected MillTool, LatheCutter or Both");
        if (holderClass == "TMillToolHolder" && toolType is not (null or "MillTool"))
            throw Error(context + ".toolType", "expected MillTool");
        if (stations is { } count)
        {
            if (Has("control") && control != "Indexed" || increment is not (null or 1) ||
                !double.IsInteger(home) || !double.IsInteger(design) || design < 0 || design >= count)
                throw Error(context + ".stations", "expected Indexed control, step 1 and integer station indices");
            increment = 1;
            control = "Indexed";
            scale *= 360d / count;
        }
        double? OptionalReal(string key) => Has(key) ? Real(fields[key], context + "." + key) : null;
        double? rapid = OptionalReal("rapidFeed");
        if (rapid is <= 0) throw Error(context + ".rapidFeed", "expected positive feed");

        int channel = Integer(fields["channel"], context + ".channel", 1, 0);
        int number = Integer(fields["number"], context + ".number",
            holder && holderClass != "TLatheCutterHolder" ? null : 0, holder ? 1 : 0);
        var image = fields["image"].ValueKind == JsonValueKind.Undefined
            ? null : ParseImage(fields["image"], context + ".image");
        string? holderType = fields["holderType"].ValueKind == JsonValueKind.Undefined ? null :
            ReadText(fields["holderType"], context + ".holderType");
        if (holderType is not (null or "LeftLatheSpindle" or "RightLatheSpindle"))
            throw Error(context + ".holderType", "expected LeftLatheSpindle or RightLatheSpindle");
        return new KinematicNode(id, parent, kind, origin, direction, address, min, max, home, design,
            control, channel, number, image)
        {
            SpindleAxis = fields["spindleAxis"].ValueKind == JsonValueKind.Undefined ? null :
                ReadText(fields["spindleAxis"], context + ".spindleAxis"),
            HolderType = holderType,
            Stations = stations, RapidFeed = rapid,
            Priority = Integer(fields["priority"], context + ".priority", 0, int.MinValue),
            Order = Has("order") ? Integer(fields["order"], context + ".order", null, int.MinValue) : null,
            ToolAxisValue = OptionalReal("toolAxisValue"),
            FeedAxes = new[] { "xAxis", "yAxis", "zAxis" }.Where(Has)
                .ToDictionary(k => k, k => ReadText(fields[k], context + "." + k)),
            DefaultClampId = Has("defaultClampId") ? Integer(fields["defaultClampId"], context + ".defaultClampId", null, -1) : null,
            InverseRotation = Has("inverseRotationDirection") ? Flag("inverseRotationDirection") : null,
            ShortestPath = Has("supportShortestPathRotation") ? Flag("supportShortestPathRotation") : null,
            ExplicitChannel = Has("channel"), Drive = drive,
            HolderClass = holderClass, ExternalSpindle = external, Scale = scale, ParameterId = parameterId,
            Unlimited = unlimited, OriginExpressions = expressions, OriginOffset = originOffset,
            ToolAxis = fields["toolAxis"].ValueKind == JsonValueKind.Undefined ? null :
                ReadText(fields["toolAxis"], context + ".toolAxis"),
            ToolType = toolType,
            Applications = KinematicApplications.Parse(fields["applications"], holderClass, toolType),
            VisibleWithTool = fields["visibleWithTool"].ValueKind == JsonValueKind.Undefined
                ? null : ReadText(fields["visibleWithTool"], context + ".visibleWithTool"),
            Increment = increment,
            HasBrake = hasBrake,
            MultiToolBlock = Marker("multiToolBlock"),
            ToolBlock = Marker("toolBlock"),
            ClampId = Has("clampId") ? Integer(fields["clampId"], context + ".clampId", null, 0) : null,
            Rotation = Vector(fields["rotation"], context + ".rotation", [0,0,0])
        };

        bool Marker(string field) => fields[field].ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.False => false,
            JsonValueKind.True => true,
            _ => throw Error(context + "." + field, "expected a Boolean")
        };
    }

    internal static KinematicImage ParseImage(JsonElement input, string context)
    {
        var fields = Fields(input, context, "path", "sha256", "allowEmptyAxis", "frame");
        string frame = ReadText(fields["frame"], context + ".frame", "local");
        if (frame is not ("local" or "machineDesign" or "machineHome"))
            throw Error(context + ".frame", "expected local, machineDesign or machineHome");
        string path = ReadText(fields["path"], context + ".path");
        string sha256 = ReadText(fields["sha256"], context + ".sha256");
        if (sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigit))
            throw Error(context + ".sha256", "expected a 64-digit hexadecimal SHA-256 digest");

        bool allowEmptyAxis = fields["allowEmptyAxis"].ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.False => false,
            JsonValueKind.True => true,
            _ => throw Error(context + ".allowEmptyAxis", "expected a Boolean")
        };
        return new(path, sha256.ToLowerInvariant(), allowEmptyAxis, frame);
    }

    internal static void CheckId(string id, string context)
    {
        try
        {
            XmlConvert.VerifyNCName(id);
        }
        catch (XmlException)
        {
            throw Error(context, "expected an XML identifier without a namespace prefix");
        }

        if (id.Length > 251 || id.EndsWith('.') || ReservedIds.Contains(id) ||
            Regex.IsMatch(id, @"\A(?:CON|PRN|AUX|NUL|(?:COM|LPT)[0-9¹²³])(?:\.|\z)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw Error(context, "reserved or invalid file name");
    }

    private static double[] Vector(JsonElement value, string context, double[]? defaultValue)
    {
        if (value.ValueKind == JsonValueKind.Undefined && defaultValue is not null)
            return defaultValue;

        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
            throw Error(context, "expected an array of three finite numbers");

        return [Real(value[0], context + "[0]"), Real(value[1], context + "[1]"), Real(value[2], context + "[2]")];
    }

    private static void Normalize(double[] direction, string context)
    {
        double largest = direction.Max(Math.Abs);
        if (largest == 0)
            throw Error(context, "direction must not be zero");

        // Scale first so length calculation also works for subnormal and very large values.
        double x = direction[0] / largest;
        double y = direction[1] / largest;
        double z = direction[2] / largest;
        double length = Math.Sqrt(x * x + y * y + z * z);
        direction[0] = x / length;
        direction[1] = y / length;
        direction[2] = z / length;
    }

    internal static Dictionary<string, JsonElement> Fields(JsonElement input, string context, params string[] allowed)
    {
        if (input.ValueKind != JsonValueKind.Object)
            throw Error(context, "expected an object");

        var fields = allowed.ToDictionary(key => key, _ => default(JsonElement), StringComparer.Ordinal);
        foreach (var property in input.EnumerateObject())
        {
            if (!fields.TryGetValue(property.Name, out var existing))
                throw Error(context + "." + property.Name, "unknown field");
            if (existing.ValueKind != JsonValueKind.Undefined)
                throw Error(context + "." + property.Name, "duplicate field");
            fields[property.Name] = property.Value;
        }

        return fields;
    }

    internal static string ReadText(JsonElement value, string context, string? defaultValue = null)
    {
        if (value.ValueKind == JsonValueKind.Undefined && defaultValue is not null)
            return defaultValue;

        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text ||
            string.IsNullOrWhiteSpace(text))
            throw Error(context, "expected a nonempty string");

        try
        {
            return XmlConvert.VerifyXmlChars(text);
        }
        catch (XmlException)
        {
            throw Error(context, "string contains invalid XML characters");
        }
    }

    private static double Real(JsonElement value, string context, double? defaultValue = null)
    {
        if (value.ValueKind == JsonValueKind.Undefined && defaultValue.HasValue)
            return defaultValue.Value;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double number) || !double.IsFinite(number))
            throw Error(context, "expected a finite number");
        return number;
    }

    private static int Integer(JsonElement value, string context, int? defaultValue, int minimum)
    {
        if (value.ValueKind == JsonValueKind.Undefined && defaultValue.HasValue)
            return defaultValue.Value;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number) || number < minimum)
            throw Error(context, $"expected an integer at least {minimum}");
        return number;
    }

    private static McpException Error(string context, string message) =>
        new($"KINEMATIC_TREE: {context}: {message}");
}

internal sealed record KinematicNode(string Id, string? Parent, string Kind, double[] Origin, double[] Direction,
    string? Address, double Min, double Max, double Home, double Design, string Control, int Channel, int Number,
    KinematicImage? Image)
{
    internal string? SpindleAxis { get; init; }
    internal string? ParameterId { get; init; }
    internal double Scale { get; init; } = 1;
    internal KinematicDrive? Drive { get; init; }
    internal bool IsMotion => Kind is "linear" or "rotary";
    internal double XmlScale => Drive?.RootRatio ?? Scale;

    internal double Displacement(double rootPosition) =>
        Drive is { Nonlinear: true } drive ? drive.Position(rootPosition) - Design :
        (rootPosition - (Drive?.RootDesign ?? Design)) * XmlScale;
    internal bool Unlimited { get; init; }
    internal bool ExternalSpindle { get; init; }
    internal string?[]? OriginExpressions { get; init; }
    internal double[]? OriginOffset { get; init; }
    internal string HolderClass { get; init; } = "TToolHolderNode";
    internal string? ToolAxis { get; init; }
    internal string? HolderType { get; init; }
    internal string? ToolType { get; init; }
    internal string[]? Applications { get; init; }
    internal string? VisibleWithTool { get; init; }
    internal double? Increment { get; init; }
    internal bool HasBrake { get; init; }
    internal int? Stations { get; init; }
    internal int Priority { get; init; }
    internal int? Order { get; init; }
    internal double? RapidFeed { get; init; }
    internal double? ToolAxisValue { get; init; }
    internal IReadOnlyDictionary<string,string> FeedAxes { get; init; } = new Dictionary<string,string>();
    internal int? DefaultClampId { get; init; }
    internal bool MultiToolBlock { get; init; }
    internal bool ToolBlock { get; init; }
    internal int? ClampId { get; init; }
    internal bool? InverseRotation { get; init; }
    internal bool? ShortestPath { get; init; }
    internal bool ExplicitChannel { get; init; }
    internal double[] Rotation { get; init; } = [0,0,0];
}

internal sealed record KinematicImage(string Path, string Sha256, bool AllowEmptyAxis, string Frame = "local");
