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

    internal static KinematicTree Parse(JsonElement definition)
    {
        const string context = "definition";
        var fields = Fields(definition, context, "name", "group", "nodes", "submachines");
        string name = ReadText(fields["name"], context + ".name");
        string group = ReadText(fields["group"], context + ".group", "Milling");
        if (group is not ("Milling" or "Turning" or "MillTurn" or "Swiss"))
            throw Error(context + ".group", "expected Milling, Turning, MillTurn or Swiss");

        JsonElement nodes = fields["nodes"];
        if (nodes.ValueKind != JsonValueKind.Array)
            throw Error(context + ".nodes", "expected an array");

        var byId = new Dictionary<string, KinematicNode>(StringComparer.OrdinalIgnoreCase);
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inputOrder = new List<KinematicNode>();
        foreach (var item in nodes.EnumerateArray())
        {
            var node = ParseNode(item, $"definition.nodes[{inputOrder.Count}]");
            if (!byId.TryAdd(node.Id, node))
                throw Error(node.Id, "duplicate node ID");
            if (node.Address is not null && !addresses.Add(node.Address))
                throw Error(node.Id + ".address", "duplicate axis address");
            inputOrder.Add(node);
        }

        if (!byId.ContainsKey("Base"))
            throw Error(context + ".nodes", "missing root node Base");

        var ordered = ParentFirst(inputOrder, byId);
        var depths = new Dictionary<string, int>();
        foreach (var node in ordered)
        {
            if (node.Parent is { } parent && byId[parent].Kind is ("tool" or "workpiece"))
                throw Error(node.Id, "holders must be leaf nodes");
            if (node.Kind == "workpiece" && byId.ContainsKey(node.Id + "WorkpieceWrapper"))
                throw Error(node.Id, "workpiece wrapper ID is already in use");
            if (node.SpindleAxis is { } spindle)
            {
                if (!byId.TryGetValue(spindle, out var rotary) || rotary.Kind != "rotary" || rotary.Id != spindle)
                    throw Error(node.Id + ".spindleAxis", "expected a rotary node ID");
                var ancestor = node.Parent;
                while (ancestor != null && ancestor != spindle) ancestor = byId[ancestor].Parent;
                if (ancestor == null) throw Error(node.Id + ".spindleAxis", "spindle must be an ancestor of the holder");
            }
            depths[node.Id] = node.Parent is null ? 0 : depths[node.Parent] + 1;
            if (depths[node.Id] > 128)
                throw Error(node.Id, "maximum tree depth is 128");
        }
        return new(name, group, ordered);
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

    private static KinematicNode ParseNode(JsonElement input, string context)
    {
        var fields = Fields(input, context, "id", "parent", "kind", "origin", "direction",
            "address", "min", "max", "home", "design", "control", "channel", "number", "image",
            "spindleAxis", "holderType", "rotation", "toolType", "increment", "hasBrake");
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
                    or "increment" or "hasBrake" => !axis,
                "toolType" => kind != "tool",
                "number" or "spindleAxis" or "holderType" => !holder,
                "rotation" => !holder && kind != "fixed",
                "image" => holder,
                "channel" => !axis && !holder,
                _ => false
            }) throw Error(context + "." + key, "field does not apply to " + kind);
        }
        var origin = Vector(fields["origin"], context + ".origin", [0, 0, 0]);
        if (kind == "base" && origin.Any(v => v != 0))
            throw Error(context + ".origin", "use a fixed child for a base offset");
        var direction = Vector(fields["direction"], context + ".direction", axis ? null : [0, 0, 1]);
        Normalize(direction, context + ".direction");

        string? address = axis ? ReadText(fields["address"], context + ".address") : null;
        if (address != null && !Regex.IsMatch(address, @"\A[A-Za-z][A-Za-z0-9_]*\z"))
            throw Error(context + ".address", "expected an axis address such as X1 or B");
        double min = Real(fields["min"], context + ".min", axis ? null : 0);
        double max = Real(fields["max"], context + ".max", axis ? null : 0);
        double home = Real(fields["home"], context + ".home", 0);
        double design = Real(fields["design"], context + ".design", 0);
        if (axis && new[] { min, max, home, design }.Any(v => !float.IsFinite((float)v)))
            throw Error(context, "axis values exceed the MachineCore range");
        if (min > max)
            throw Error(context + ".min", "must be less than or equal to max");
        if (home < min || home > max)
            throw Error(context + ".home", "outside [min, max]");
        if (design < min || design > max)
            throw Error(context + ".design", "outside [min, max]");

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

        int channel = Integer(fields["channel"], context + ".channel", 1, 0);
        int number = Integer(fields["number"], context + ".number", holder ? null : 0, holder ? 1 : 0);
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
            ToolType = toolType,
            Increment = increment,
            HasBrake = hasBrake,
            Rotation = Vector(fields["rotation"], context + ".rotation", [0,0,0])
        };
    }

    private static KinematicImage ParseImage(JsonElement input, string context)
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

    private static void CheckId(string id, string context)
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

    private static Dictionary<string, JsonElement> Fields(JsonElement input, string context, params string[] allowed)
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

    private static string ReadText(JsonElement value, string context, string? defaultValue = null)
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
    internal string? HolderType { get; init; }
    internal string? ToolType { get; init; }
    internal double? Increment { get; init; }
    internal bool HasBrake { get; init; }
    internal double[] Rotation { get; init; } = [0,0,0];
}

internal sealed record KinematicImage(string Path, string Sha256, bool AllowEmptyAxis, string Frame = "local");
