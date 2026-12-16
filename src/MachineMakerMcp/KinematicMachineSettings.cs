using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "list_machine_settings", ReadOnly = true, Idempotent = true),
     Description("Перечислить поля definition.machineSettings, типы и варианты значений для создания или правки комплекта. " +
        "Настройки берутся из встроенного каталога. Текущие значения показывает inspect_kinematic_template.")]
    public static string ListMachineSettings() => JsonSerializer.Serialize(new
    {
        schema = "mm.machine-settings/1", groups = KinematicMachineSettings.Groups,
        chucks = new { selector = "mechanism", choices = KinematicChuckSettings.Planes },
        coolants = new { minNumber = 1, maxNumber = 20, fields = KinematicMachineSettings.Tube }
    }, JsonSerializerOptions.Web);
}

internal static class KinematicMachineSettings
{
    internal sealed record Field(string Key, string XmlPath, string Kind = "boolean", string[]? Choices = null);

    private const string Control = "ControlData/";
    private const string Rotary = Control + "RotaryTrans/";
    private const string Local = Control + "LocalCS/";
    private const string Euler = Local + "EulerAnglesType/";
    private const string Origin = Control + "OriginParams/";
    private const string Spatial = Control + "SpatialArcs/";

    private static Field[] Compensation(string prefix) =>
    [
        new("toolTip", prefix + "IsToolTipCompensated"),
        new("workpieceZero", prefix + "IsWorkpieceZeroCompensated"),
        new("coordinateAxes", prefix + "IsCoordinateAxesCompensated")
    ];

    internal static readonly Dictionary<string, Field[]> Groups = new(StringComparer.Ordinal)
    {
        ["files"] = [new("postprocessor", "SPPFile", "reference"), new("interpreter", "SNCIFile", "reference")],
        ["assembly"] =
        [
            new("developer", "Developer", "text"), new("priority", "Priority", "integer"),
            new("reordering", "DefaultReordering", "enum", ["NoReorder", "ToolChanges", "SwissLathe"])
        ],
        ["radiusCompensation"] =
        [
            new("normalApproach", Control + "RadiusCompensationParams/NormalApproach"),
            new("sharpCornerDeg", Control + "RadiusCompensationParams/SharpCorner", "angle")
        ],
        ["toolFrame"] =
        [
            new("format", Control + "ToolFrameOutput/Format", "enum",
                ["NormalVector", "Quaternion", "EulerXYZ", "EulerXZY", "EulerYXZ", "EulerYZX", "EulerZXY",
                "EulerZYX", "EulerXYX", "EulerXZX", "EulerYXY", "EulerYZY", "EulerZXZ", "EulerZYZ", "FixedABC",
                "FixedXZY", "FixedYXZ", "FixedYZX", "FixedZXY", "FixedZYX", "FixedXYX", "FixedXZX", "FixedYXY",
                "FixedYZY", "FixedZXZ", "FixedZYZ", "TwoAngAB", "TwoAngAC", "TwoAngBA", "TwoAngBC",
                "AxisAngleRad", "AxisAngleDeg"]),
            new("machineStateFlags", Control + "ToolFrameOutput/SetMachineStateFlags"),
            new("contactNormal", Control + "ToolFrameOutput/SetContactNormal")
        ],
        ["arcs"] =
        [
            new("enabled", Control + "UseArc"), new("xy", Control + "UseArcInXY"),
            new("yz", Control + "UseArcInYZ"), new("zx", Control + "UseArcInZX"),
            new("division", Control + "CirclesDivision", "enum", ["Halves", "Quadrants", "DoNotBreak"]),
            new("minLengthMm", Control + "MinArcLength", "nonnegative"),
            new("maxRadiusMm", Control + "MaxArcRadius", "positive"),
            new("middleOrientation", Spatial + "ConsiderMiddleOrient"),
            new("spatial", Spatial + "Supported"), new("minDistanceMm", Spatial + "MinDistance", "nonnegative"),
            new("reorientation", Spatial + "ReorientationMode", "enum", ["rmPath", "rmBaseCS"])
        ],
        ["interpolation"] =
        [
            new("polar", Rotary + "PolarAvailable"), new("cncPolar", Rotary + "CNCSupPolar"),
            new("cylindrical", Rotary + "CylindAvailable"), new("cncCylindrical", Rotary + "CNCSupCylind"),
            new("rapidInside", Rotary + "AllowRapidInsideCNCInterpolation"),
            new("startFromC0", Rotary + "OldPPCompatibility")
        ],
        ["indexed5Axis"] = Compensation(Control + "Indexed5AxisCompensationMode/"),
        ["tcpm"] =
        [
            new("available", Rotary + "TCPMAvailable"), new("defaultOn", Rotary + "TCPMDefault"),
            new("disableIfOverturn", Rotary + "DisableTCPMifOverturn"),
            .. Compensation(Control + "TCPM5AxisCompensationMode/")
        ],
        ["localCS"] =
        [
            new("defaultState", Local + "DefaultState", "enum", ["Unavailable", "Off", "Auto"]),
            new("positioning", Local + "PositioningMode", "enum", ["Stay", "Turn", "Move"]),
            new("spatial", Local + "IsSpatial"),
            new("sequence", Euler + "RotationsSequence", "enum", ["XYZ", "XZY", "YXZ", "YZX", "ZXY", "ZYX",
                "XYX", "XZX", "YXY", "YZY", "ZXZ", "ZYZ", "AxisAngle", "AB", "AC", "BA", "BC"]),
            new("movableAxes", Euler + "RotationsAroundMovableAxes"), new("degrees", Euler + "AnglesInDegrees"),
            new("moveWithTable", Local + "MoveAutoLCSWithTable"),
            new("rotationLaw", Local + "AutoLCSRotationLaw", "enum", ["SnapToToolCS", "SnapToMachineCS",
                "SnapToWrkpieceCS", "ExcludeA", "ExcludeB", "ExcludeC"]),
            new("turningLaw", Local + "TurnAutoLCSRotationLaw", "enum", ["ZAlongTurn_XAlongTool",
                "ZAlongTurn_MinusXAlongTool", "ZAlongTool_XbySnapRule"]),
            new("rotatableWCS", Local + "RotatableWCS")
        ],
        ["origins"] =
        [
            new("prefix", Origin + "Prefix", "text"), new("first", Origin + "InitialNum", "integer"),
            new("step", Origin + "IncStep", "integer"), new("newForPart", Origin + "CreateNewOriginForPart")
        ],
        ["robot"] =
        [
            new("moveWcsWithBase", Local + "MoveWCSwithRobotBase"),
            new("wcsAxis", Local + "RobotBaseAxisID", "linearAxis"),
            new("wristToleranceDeg", Control + "Singularities/Wrist", "nonnegative"),
            new("redundantAxis", Control + "RedundantAxis", "enum", ["None", "KukaLBRiiwa", "NITIProgress", "NITIProgress3"]),
            new("swapToolAndWorkpieceFrames", Control + "ToolFrameOutput/SwapToolAndWorkpieceFrames")
        ],
        ["simulation"] =
        [
            new("toolChange", "SimulateToolChange"), new("revolutionBodies", "Simulation/RevBodySim"),
            new("method", "Simulation/Simulation_Method", "enum", ["smSolid", "smVoxel", "smVoxel5d"]),
            new("resolution", "Simulation/Simulation_Resolution", "enum", ["srLow", "srStandard", "srHigh"]),
            new("gougeToleranceMm", "Simulation/GougeDetectionTolerance", "positive"),
            new("checkSpindleDirection", "Simulation/CheckSpindleDirection"),
            new("activePartOnly", "Simulation/ShowActivePartOnly")
        ]
    };

    internal static readonly Field[] Tube =
    [
        new("supported", "Supported"), new("name", "TubeName", "text"), new("switchTime", "SwitchTime", "nonnegative")
    ];

    internal static void Apply(XElement machine, JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return;
        var groups = KinematicTree.Fields(input, "machineSettings", [.. Groups.Keys, "coolants", "chucks"]);
        foreach (var (group, fields) in Groups)
            if (groups[group].ValueKind != JsonValueKind.Undefined)
            {
                if (group == "robot" && !KinematicAssembly.IsRobot(machine)) throw Invalid(group);
                Write(machine, groups[group], group, fields);
                if (group == "robot")
                {
                    var robot = groups[group];
                    if (robot.TryGetProperty("moveWcsWithBase", out var moves) && moves.ValueKind == JsonValueKind.False)
                    {
                        if (robot.TryGetProperty("wcsAxis", out _)) throw Invalid("robot.wcsAxis");
                        string path = Local + "RobotBaseAxisID";
                        if (Resolve(machine, path, false) != null)
                        {
                            var current = Resolve(machine, path, true)!;
                            if (current.HasElements || current.Attributes().Any(a => a.Name.LocalName is not
                                ("ID" or "Type" or "DefaultValue" or "Caption"))) throw Invalid("robot.wcsAxis");
                            current.Remove();
                        }
                    }
                    else if (robot.TryGetProperty("wcsAxis", out _) && !robot.TryGetProperty("moveWcsWithBase", out _))
                        Write(machine, JsonSerializer.SerializeToElement(new {moveWcsWithBase = true}), group, fields);
                }
            }
        KinematicChuckSettings.Apply(machine, groups["chucks"]);
        if (groups["coolants"] is not { ValueKind: not JsonValueKind.Undefined } coolants) return;
        if (coolants.ValueKind != JsonValueKind.Array || coolants.GetArrayLength() is < 1 or > 20)
            throw Invalid("coolants");
        var seen = new HashSet<int>();
        foreach (var tube in coolants.EnumerateArray())
        {
            if (tube.ValueKind != JsonValueKind.Object || !tube.TryGetProperty("number", out var n) ||
                n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out int number) || number is < 1 or > 20 ||
                !seen.Add(number)) throw Invalid("coolants.number");
            Write(Resolve(machine, $"Coolants/Coolant{number}", true)!, tube, "coolants", Tube, true);
        }
    }

    // These are portable references in the scheme. They are never opened, resolved or loaded by MCP.
    internal static bool ValidReference(string key, string value)
    {
        if (value.Length is 0 or > 512 || value.Any(char.IsControl)) return false;
        var path = value.Replace('/', '\\');
        foreach (var prefix in new[] { @"$(PROGRAM_PERSONAL)\", @"$(PROGRAM_COMMON_DOCUMENTS)\", @"$(SUPPLEMENT_FOLDER)\" })
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                path = path[prefix.Length..];
                break;
            }
        if (path.Contains('$') || path.Contains('[') || path.Contains(']')) return false;
        try { LocalSnapshot.PathParts(@"C:\" + path, "REFERENCE"); }
        catch (McpException) { return false; }
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return key == "postprocessor" ? ext is ".sppx" or ".spp" or ".dll" : ext.Length > 1;
    }

    internal static string LinearAxis(XElement root, string id)
    {
        var schema = Resolve(root, "Schema", false);
        var axes = schema?.Descendants().Where(e => KinematicCollisions.Id(e) == id &&
            (string?)Resolve(e, "AxisType", false)?.Attribute("DefaultValue") == "Linear").Take(2).ToArray();
        if (axes is not [var axis] || axis.Ancestors().TakeWhile(e => e != schema)
            .Any(e => (string?)Resolve(e, "AxisType", false)?.Attribute("DefaultValue") == "Rotary"))
            throw Invalid("robot.wcsAxis");
        return id;
    }

    private static void Write(XElement root, JsonElement input, string group, Field[] fields, bool tube = false)
    {
        var keys = fields.Select(f => f.Key).ToList();
        if (tube) keys.Add("number");
        var values = KinematicTree.Fields(input, "machineSettings." + group, keys.ToArray());
        if (fields.All(f => values[f.Key].ValueKind == JsonValueKind.Undefined)) throw Invalid(group);
        foreach (var field in fields)
        {
            var value = values[field.Key];
            if (value.ValueKind == JsonValueKind.Undefined) continue;
            string name = group + "." + field.Key;
            string raw = field.Kind switch
            {
                "reference" when value.ValueKind == JsonValueKind.String && ValidReference(field.Key, value.GetString()!) =>
                    value.GetString()!.Replace('/', '\\'),
                "linearAxis" when value.ValueKind == JsonValueKind.String => LinearAxis(root, KinematicTree.ReadText(value, name)),
                "boolean" when value.ValueKind is JsonValueKind.True or JsonValueKind.False => value.GetBoolean().ToString(),
                "integer" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var integer) =>
                    integer.ToString(CultureInfo.InvariantCulture),
                "enum" when value.ValueKind == JsonValueKind.String && field.Choices!.Contains(value.GetString()) =>
                    value.GetString()!,
                "text" when value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 128 =>
                    KinematicTree.ReadText(value, name),
                "angle" when value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var angle) &&
                    angle is >= 0 and <= 180 => angle.ToString("R", CultureInfo.InvariantCulture),
                "positive" or "nonnegative" when value.ValueKind == JsonValueKind.Number &&
                    value.TryGetDouble(out var number) && float.IsFinite((float)number) &&
                    (field.Kind == "positive" ? (float)number > 0 : number >= 0) => number.ToString("R", CultureInfo.InvariantCulture),
                _ => throw Invalid(name)
            };
            var leaf = Resolve(root, field.XmlPath, true)!;
            if (leaf.HasElements || !string.IsNullOrWhiteSpace(leaf.Value) ||
                leaf.Attributes().Any(a => a.Name.LocalName.Equals("DefaultValueExpression", StringComparison.OrdinalIgnoreCase) ||
                    a.Name != "DefaultValue" && a.Name.LocalName.Equals("DefaultValue", StringComparison.OrdinalIgnoreCase)))
                throw Invalid(name);
            leaf.SetAttributeValue("DefaultValue", raw);
        }
    }

    // Inspect only explicit values. Inherited defaults, expressions and foreign
    // enumerations stay in their original XML and are not materialized on edit.
    internal static Dictionary<string, object> Describe(XElement machine)
    {
        var result = new Dictionary<string, object>();
        foreach (var (group, fields) in Groups)
        {
            if (group == "robot" && !KinematicAssembly.IsRobot(machine)) continue;
            var values = Read(machine, fields);
            if (values.Count > 0) result.Add(group, values);
        }
        var chucks = KinematicChuckSettings.Describe(machine);
        if (chucks.Length > 0) result["chucks"] = chucks;
        var tubes = new List<Dictionary<string, object>>();
        for (int number = 1; number <= 20; number++)
        {
            if (Resolve(machine, $"Coolants/Coolant{number}", false) is not { } entry) continue;
            var values = Read(entry, Tube);
            if (values.Count == 0) continue;
            values["number"] = number;
            tubes.Add(values);
        }
        if (tubes.Count > 0) result["coolants"] = tubes;
        return result;
    }

    private static Dictionary<string, object> Read(XElement root, Field[] fields)
    {
        var result = new Dictionary<string, object>();
        foreach (var field in fields)
        {
            var leaf = Resolve(root, field.XmlPath, false);
            if (leaf == null || leaf.HasElements || leaf.Attribute("DefaultValueExpression") != null ||
                leaf.Attribute("DefaultValue") is not { } raw) continue;
            object? value = field.Kind switch
            {
                "reference" when ValidReference(field.Key, raw.Value) => raw.Value,
                "linearAxis" when !string.IsNullOrWhiteSpace(raw.Value) && raw.Value.Length <= 128 => raw.Value,
                "boolean" when bool.TryParse(raw.Value, out var flag) => flag,
                "integer" when int.TryParse(raw.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
                "text" when !string.IsNullOrWhiteSpace(raw.Value) && raw.Value.Length <= 128 => raw.Value,
                "enum" when field.Choices!.Contains(raw.Value) => raw.Value,
                "angle" when double.TryParse(raw.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var angle)
                    && angle is >= 0 and <= 180 => angle,
                "positive" or "nonnegative" when double.TryParse(raw.Value, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out var d) && float.IsFinite((float)d) && (field.Kind == "positive" ? (float)d > 0 : d >= 0) => d,
                _ => null
            };
            if (value != null) result.Add(field.Key, value);
        }
        return result;
    }

    private static XElement? Resolve(XElement root, string path, bool write)
    {
        foreach (var name in path.Split('/'))
        {
            var matches = root.Elements().Where(e => string.Equals(KinematicCollisions.Id(e), name,
                StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length == 0)
            {
                if (!write) return null;
                var child = new XElement(name);
                root.Add(child);
                root = child;
                continue;
            }
            if (matches.Length != 1 || KinematicCollisions.Id(matches[0]) != name ||
                matches[0].Name != name && matches[0].Name != "SCType")
            {
                if (write) throw Invalid(path);
                return null;
            }
            root = matches[0];
            if (write && root.Attributes().Any(a => a.Name.LocalName is "ReadOnly" or "ViewOnly" or "Obsolete" &&
                    !string.Equals(a.Value, "false", StringComparison.OrdinalIgnoreCase)))
                throw Invalid(path);
        }
        return root;
    }

    private static McpException Invalid(string name) => new("KINEMATIC_MACHINE_SETTINGS: " + name);
}
