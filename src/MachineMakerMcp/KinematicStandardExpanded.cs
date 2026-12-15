using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class KinematicStandard
{
    private static readonly HashSet<string> ExpandedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Boolean", "ComplexType", "Double", "DynamicArray", "Enumerated", "Integer", "None", "String",
        "SubMachine", "SubMachine5x", "TrevisanSubMachine", "TAxisCPosition", "TAxisXPosition",
        "TAxisYPosition", "TAxisZPosition", "TCaseNode", "TJ23ValuePair", "TLatheCutterHolder",
        "TMachineAxis", "TMachineFlipType", "TMachineNode", "TMachineStateParameter", "TMillToolHolder",
        "TRotateX", "TRotateY", "TRotateZ", "TToolAxisX", "TToolAxisY", "TToolAxisZ", "TToolHolderNode",
        "TTranslateX", "TTranslateY", "TTranslateZ", "TWorkpieceHolderNode"
    };

    // These are declarations in SwissTemplate.xml, not types supplied by the caller.
    private static readonly Dictionary<string, string> SwissLocalTypes = new(StringComparer.Ordinal)
    {
        ["TToolParams"] = "ComplexType", ["TODToolParams"] = "TToolParams",
        ["TCntToolParams"] = "TToolParams", ["TAxialToolParams"] = "TToolParams",
        ["TODTurnTool"] = "TLatheCutterHolder", ["TODMillTool"] = "TMillToolHolder",
        ["TBackTool"] = "TToolHolderNode", ["TBackMillTool"] = "TMillToolHolder",
        ["TBackTurnTool"] = "TLatheCutterHolder", ["TMainAxialTool"] = "TToolHolderNode",
        ["TSubAxialTool"] = "TToolHolderNode", ["TFrontDriveMillHolder"] = "TMillToolHolder",
        ["TSubTool"] = "TToolHolderNode", ["ODEmptyBlock"] = "TMachineNode", ["ODBlockSelector"] = "TCaseNode",
        ["BackEmptyBlock"] = "TMachineNode", ["BackBlockSelector"] = "TCaseNode",
        ["AxBlockSelector"] = "TCaseNode", ["SubDefaultBlock"] = "TMachineNode", ["SubBlockSelector"] = "TCaseNode"
    };

    private static readonly HashSet<string> ExpandedElements = new(StringComparer.Ordinal)
    {
        "A", "AbsHalves", "AbsQuadrants", "ActiveNode", "AdditionalTransform", "Address",
        "AllowRapidInsideCNCInterpolation", "ApproachCommands", "ApproachRule", "AxisType",
        "B", "BlockNumber", "C", "Channel", "CirclesDivision", "CNCSupCylind", "CNCSupPolar",
        "Color", "ConstantTime", "ConsiderMiddleOrient", "ControlData", "Cutter6D", "CylindAvailable",
        "DefaultClampID", "DefaultFlips", "DefaultLaw", "DefaultReordering", "DefaultState", "DigitsTolerance",
        "Direction", "Enabled", "EulerAnglesType", "Flip5x", "Format", "G", "GenerateMultiGotoForLinearMotions",
        "GougeDetectionTolerance", "Gripper", "Group", "HasBrake", "HolderType", "ID", "Incr",
        "Indexed5AxisCompensationMode", "InitialNum", "InitialValue", "InverseRotationDirection",
        "IsCoordinateAxesCompensated", "IsSpatial", "IsToolTipCompensated", "IsWorkpieceZeroCompensated",
        "KukaLBRiiwa", "LatheCutter", "Leads", "LocalCS", "MachineDimensions", "MachineStateParameters",
        "Matrix", "Max", "MaxArcRadius", "MillTool", "Min", "MinArcLength", "MinDistance",
        "NITIProgress", "NITIProgress3", "NonSphericalWrist", "NormalApproach", "OldPPCompatibility",
        "Order", "OriginG54BaseNode", "OriginParams", "OutputMode", "ParameterName", "Parameters",
        "PolarAvailable", "Pos", "PositioningMode", "PossibleChildren", "PossibleTypes", "Prefix", "Priority",
        "R", "RadiusCompensationParams", "RapidFeed", "RapidTimeCalculationMethod", "RedundantAxis",
        "ReorientationMode", "ReturnCommands", "ReturnRule", "RotaryTrans", "RotatableWCS",
        "RotateAutoLCSWithTable", "RotationsAroundMovableAxes", "RotationsSequence",
        "Scale", "SCArray", "Schema", "SCType", "SetMachineStateFlags", "ShowActivePartOnly",
        "SimulateToolChange", "Simulation", "Simulation_Method", "SimulationResolution", "Singularities",
        "SpatialArcs", "SubMachinesList", "Supported", "SupportedToolTypes", "TCPM5AxisCompensationMode",
        "TCPMAvailable", "TCPMDefault", "ToolAxisID", "ToolChange", "ToolChangeMachineState",
        "ToolChangeTimeCalculationLaw", "ToolFrameOutput", "ToolNode", "ToolNumber", "TToolChangeTimeConstant",
        "UseArc", "UseArcInXY", "UseArcInYZ", "UseArcInZX", "Using", "Visible", "VisualProperties",
        "WrkNode", "Wrist", "X", "XAxisID", "Y", "YAxisID", "Z", "ZAxisID"
    };

    private static readonly Regex StockLiteral = new(
        @"\A[\p{L}\p{M}\p{N}\p{Zs}_.,+*\-\[\](){},;=^%°\r\n\t]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex FileLiteral = new(
        @"\.(?:bmp|ch|exe|gif|jpe?g|osd|png|spp|stp|step|stl|svg|txt|xml|zip)(?:\z|[^\p{L}\p{N}_])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static XDocument Expand(string id, string hash, string name, string machineId, Guid guid,
        System.Text.Json.JsonElement properties = default)
    {
        var (stock, _) = Read(id, hash);
        var result = ProjectExpanded(stock, name, machineId, guid);
        KinematicStandardProperties.Apply(stock, result.Root!.Element("SCType")!, properties);
        return result;
    }

    internal static XDocument ProjectExpanded(XElement stock, string name, string machineId, Guid guid)
    {
        string? standard = AttributeName(stock, "ID");
        if (standard == null || !CanResolve(standard) || TypeName(stock) != "AbstractMachine")
            throw new McpException(Invalid);
        bool robot = IsRobotLayout(standard);
        bool swiss = standard == "SwissLathe2ChannelTemplate";
        var declarations = swiss && stock.Parent != null
            ? stock.Parent.Elements("SCType").ToLookup(KinematicCollisions.Id, StringComparer.Ordinal)
            : null;
        var machine = new XElement("SCType", new XAttribute("ID", machineId), new XAttribute("Type", "AbstractMachine"),
            new XAttribute("Enabled", "True"), new XAttribute("Caption", name),
            Literal("GUID", guid.ToString("B")), Literal("Name", name));
        machine.Add(stock.Elements().Where(e => e.Name != "GUID" && e.Name != "Name" && e.Name != "Comment" &&
            e.Name != "Image" && e.Name != "Icon" && e.Name != "SPPFile").Select(e => Field(e, 0)));
        var schema = Part(machine, "Schema");
        var state = Part(machine, "MachineStateParameters");
        string? group = (string?)Part(machine, "Group").Attribute("DefaultValue");
        if (group != (standard switch
            {
                "AbstractMillMachine" => "Milling",
                "AbstractWireEDMMachine" => "WireEDM",
                "AbstractArticulatedRobot" => "Robot",
                _ when robot => "Robot",
                _ => "LatheMilling"
            })) throw new McpException(Invalid);

        var knownAxes = Axes(state).ToHashSet();
        foreach (var axis in state.Elements())
        {
            if (!knownAxes.Contains(axis) || Address(axis) is not { } address)
                throw new McpException(Invalid + ": axis " + KinematicCollisions.Id(axis));
            if (axis.Element("Address") == null) axis.AddFirst(Literal("Address", address));
        }
        foreach (var axis in schema.Descendants("SCType").Where(e => TypeName(e) is
            "TMachineAxis" or "TToolAxisX" or "TToolAxisY" or "TToolAxisZ"))
        {
            if (axis.Element("AxisType") == null) axis.AddFirst(Literal("AxisType", "Linear"));
            if (TypeName(axis) is "TToolAxisX" or "TToolAxisY" or "TToolAxisZ" && axis.Element("ParameterName") == null)
                axis.AddFirst(Literal("ParameterName", "Axis" + TypeName(axis)![^1] + "Pos"));
        }
        return new XDocument(new XElement("SCCollection", new XAttribute("ID", ""), machine));

        XElement Field(XElement input, int depth)
        {
            if (depth > 140 || input.Name.Namespace != XNamespace.None || !ExpandedElements.Contains(input.Name.LocalName) &&
                !(robot && IsRobotMember(input.Name.LocalName)))
                throw Unsupported(input);
            string key = KinematicCollisions.Id(input);
            string? type = TypeName(input);
            bool typed = input.Attribute("Type") != null || input.Attribute("type") != null;
            if (!Identifier(key) || key.Contains("Path", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("File", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("Resource", StringComparison.OrdinalIgnoreCase) ||
                key is "External" or "Include" or "Import" or "Ref" or "Reference" or "Src" or "Uri" or "Href" or "SchemeContentHash" ||
                input.Name == "SCType" && (!typed || input.Attribute("ID") == null) ||
                typed && type == null || type == "AbstractMachine") throw Unsupported(input);

            var field = new XElement(input.Name);
            if (type != null)
            {
                if (swiss && SwissLocalTypes.TryGetValue(type, out var parentType))
                {
                    if (declarations?[type].ToArray() is not [var declared] || TypeName(declared) != parentType)
                        throw Unsupported(input);
                    var expanded = Field(declared, depth + 1);
                    field.Add(expanded.Attributes().Where(a => a.Name != "ID").Select(a => new XAttribute(a)));
                    field.Add(expanded.Elements().Select(e => new XElement(e)));
                }
                else if (ExpandedTypes.Contains(type) || robot && (type == "TComplexTransformation3d" ||
                    IsExternalRobotTool(type))) field.SetAttributeValue("Type", type);
                else throw Unsupported(input);
            }

            foreach (var a in input.Attributes())
            {
                if (a.Name.Namespace != XNamespace.None) throw Unsupported(input);
                switch (a.Name.LocalName)
                {
                    case "Type" or "type":
                        break;
                    case "ImageFile" when input.Name == "SCType" && type is "None" or "none" or "TMachineFlipType":
                        break; // Installation icon on the robot's enumerated options.
                    case "ID" or "Caption" or "DefaultValue" or "Enabled" or "Visible" or "Compact" or "Expanded"
                        or "AxisIdx" or "DimensionKind" or "EnumPresenter" or "InchDefaultValue" or "IsRadioEdit"
                        or "IsStructural" or "Parent" or "Priotity" or "RadioEditValue" or "Use3DModelColors"
                        or "IsFloor" or "ClickThrough" or "IsMachineEnclosure":
                        if (!SafeStockValue(a.Name.LocalName, a.Value) &&
                            !(robot && RobotRatio(a.Name.LocalName, a.Value))) throw Unsupported(input);
                        field.SetAttributeValue(a.Name, a.Value);
                        break;
                    default:
                        throw Unsupported(input);
                }
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in input.Nodes())
            {
                if (node is XElement child)
                {
                    if (child.Name == "ImageFile" && (input.Name == "Schema" || OsdTools.IsBranchElement(field)) &&
                        !child.HasElements && string.IsNullOrWhiteSpace(child.Value) &&
                        child.Attributes().All(a => a.Name == "DefaultValue" || a.Name == "CHFileName" ||
                            robot && a.Name == "Enabled" && bool.TryParse(a.Value, out _))) continue;
                    if (robot && TypeName(child) == "FileName" && AttributeName(child, "ID") == "ImageFileName" &&
                        !child.HasElements && (string?)child.Attribute("DefaultValue") == "") continue;
                    if (robot && child.Name == "Scale" && seen.Contains("Scale"))
                    {
                        if (XNode.DeepEquals(input.Element("Scale"), child)) continue;
                        throw new McpException("KINEMATIC_ROBOT_CONFLICT: " + key + ".Scale");
                    }
                    if (!seen.Add(KinematicCollisions.Id(child)) && input.Name != "SCArray") throw Unsupported(child);
                    if (input.Name == "SCArray")
                    {
                        field.Add(Field(child, depth + 1));
                        continue;
                    }
                    Overlay(field, Field(child, depth + 1));
                }
                else if (node is XText t && !string.IsNullOrWhiteSpace(t.Value))
                {
                    if (robot && !input.HasElements && (input.Name == "NodeID" && Identifier(t.Value) ||
                        input.Name == "WithChildren" && bool.TryParse(t.Value, out _)))
                    {
                        field.Value = t.Value;
                        continue;
                    }
                    if (input.Name != "ConstantTime" || input.HasElements ||
                        !double.TryParse(t.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                        !double.IsFinite(value)) throw Unsupported(input);
                    field.Value = t.Value;
                }
                else if (node is not (XText or XComment)) throw Unsupported(input);
            }
            return field;
        }
    }

    // Typed fields declared by a Swiss helper can be overridden by plain named fields on an instance.
    private static void Overlay(XElement parent, XElement child)
    {
        string key = KinematicCollisions.Id(child);
        var prior = parent.Elements().SingleOrDefault(e => KinematicCollisions.Id(e) == key);
        if (prior != null)
        {
            if (child.Name == "SCType" && (prior.Name != child.Name || TypeName(prior) != TypeName(child)))
                throw Unsupported(child);
            foreach (var a in child.Attributes()) prior.SetAttributeValue(a.Name, a.Value);
            if (child.Name == "SCArray") prior.ReplaceNodes(child.Nodes().ToArray());
            else if (child.HasElements)
                foreach (var member in child.Elements()) Overlay(prior, new XElement(member));
            else if (!string.IsNullOrWhiteSpace(child.Value)) prior.Value = child.Value;
        }
        else parent.Add(child);
    }

    internal static bool SafeStockValue(string key, string value) =>
        value.Length <= 2048 && (key == "Caption" && value == "[LinearUnits$]" ||
            StockLiteral.IsMatch(value) && !FileLiteral.IsMatch(value));

    private static McpException Unsupported(XElement field) =>
        new(Invalid + ": unsupported element " + field.Name.LocalName +
            (AttributeName(field, "ID") is { } id ? " " + id : ""));
}
