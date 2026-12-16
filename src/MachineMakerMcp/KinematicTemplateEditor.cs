using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class KinematicTemplateEditor
{
    internal const string Error = "KINEMATIC_EDITOR_TEMPLATE_PROFILE";
    private static readonly HashSet<string> MachineTypes = new(StringComparer.Ordinal)
    {
        "AbstractMachine", "AbstractMillMachine", "AbstractWireEDMMachine",
        "AbstractArticulatedRobot", "SwissLathe2ChannelTemplate"
    };

    private static readonly HashSet<string> FieldTypes = new(StringComparer.Ordinal)
    {
        "String", "Boolean", "Integer", "Double", "Float", "Real",
        "SubMachine", "SubMachine5x", "TrevisanSubMachine",
        "TAxisCPosition", "TAxisXPosition", "TAxisYPosition", "TAxisZPosition",
        "TToolAxisX", "TToolAxisY", "TToolAxisZ",
        "TMachineAxis", "TMachineNode", "TMachineStateParameter", "TWorkpieceHolderNode",
        "TToolHolderNode", "TLatheCutterHolder", "TMillToolHolder", "TCutter6DToolHolder",
        "TMachineEquipmentBaseNode", "TCaseNode", "TComplexTransformation3d",
        "TRotateX", "TRotateY", "TRotateZ", "TTranslateX", "TTranslateY", "TTranslateZ",
        "ComplexType", "DynamicArray", "Enumerated", "None", "none", "TJ23ValuePair", "TMachineFlipType",
        "boolean", "double", "integer", "string"
    };

    private static readonly HashSet<string> Attributes = new(StringComparer.Ordinal)
    {
        "ID", "Type", "type", "Caption", "DefaultValue", "Enabled", "Use3DModelColors", "IsFloor"
    };

    internal static string? Type(XElement element) =>
        (string?)element.Attribute("Type") ?? (string?)element.Attribute("type");

    private static string Id(XElement element) => (string?)element.Attribute("ID") ?? element.Name.LocalName;

    [GeneratedRegex(@"\A[\p{L}_][\p{L}\p{Nd}_-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\A[\p{L}\p{M}\p{N}\p{Zs}_.,+*\-\[\](){},;=^%°\r\n\t]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Literal();

    [GeneratedRegex(@"\AImages\\[A-Za-z_][A-Za-z0-9_]{0,63}\.osd\z", RegexOptions.CultureInvariant)]
    private static partial Regex Model();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex PropertyReference();

    internal static XElement Validate(XDocument doc, string id)
    {
        if (doc.Nodes().SingleOrDefault(n => n is XElement) is not XElement root || root.Name != "SCCollection" ||
            root.Attributes().ToArray() is not [var rootId] || rootId.Name != "ID" || rootId.Value != "" ||
            root.Elements().ToArray() is not [var machine] || machine.Name != "SCType" ||
            (string?)machine.Attribute("ID") != id || Type(machine) is not { } type || !MachineTypes.Contains(type) ||
            (string?)machine.Attribute("Enabled") != "True" ||
            machine.Attribute("Caption") == null ||
            root.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)) ||
            machine.Elements("Schema").Count() != 1 || machine.Elements("MachineStateParameters").Count() != 1)
            throw new McpException(Error);

        KinematicApplications.ValidateLinks(machine.Element("Schema")!);
        // These are packaged logical names. The isolated reader has no OSD or CH files.
        foreach (var e in root.Descendants())
        {
            if (e.Ancestors().Take(161).Count() > 160 || e.Name.Namespace != XNamespace.None ||
                !Identifier().IsMatch(e.Name.LocalName) || !Identifier().IsMatch(Id(e)) ||
                e.Attribute("Type") is { } primary && e.Attribute("type") is { } alternate && primary.Value != alternate.Value ||
                e != machine && (Type(e) is { } fieldType ? !FieldTypes.Contains(fieldType) : e.Name == "SCType") ||
                e.Nodes().Any(n => n is not XElement and not XText and not XComment ||
                    n is XText t && (e.HasElements ? !string.IsNullOrWhiteSpace(t.Value) : !Literal().IsMatch(t.Value))))
                throw new McpException(Error);
            string key = Id(e);
            if (e.Parent == machine && e.Name.LocalName is ("SNCIFile" or "SPPFile") &&
                e.Name.LocalName == key && !e.HasElements && string.IsNullOrWhiteSpace(e.Value) &&
                e.Attributes().All(a => a.Name == "DefaultValue") &&
                (string?)e.Attribute("DefaultValue") is { } reference &&
                KinematicMachineSettings.ValidReference(key == "SPPFile" ? "postprocessor" : "interpreter", reference))
                continue;
            if (key.Equals("ImageFile", StringComparison.OrdinalIgnoreCase) && e.Name != "ImageFile" ||
                key.Contains("Path", StringComparison.OrdinalIgnoreCase) && key != "SupportShortestPathRotation" ||
                key != "ImageFile" && (key.Contains("File", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("Resource", StringComparison.OrdinalIgnoreCase) ||
                key is "Include" or "Import" or "External" or "SchemeContentHash" or EditorBuild.Node ||
                key.Equals("Ref", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Reference", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Src", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Uri", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Href", StringComparison.OrdinalIgnoreCase)))
                throw new McpException(Error);

            if (e.Name == "ImageFile")
            {
                string? model = (string?)e.Attribute("DefaultValue");
                string? hull = (string?)e.Attribute("CHFileName");
                if (e.HasElements || !string.IsNullOrWhiteSpace(e.Value) || model == null ||
                    model.Length != 0 && !Model().IsMatch(model) ||
                    hull != null && (model.Length == 0 || hull != model[..^4] + ".ch"))
                    throw new McpException(Error);
                if (model.Length != 0)
                {
                    string keyName = model[7..^4];
                    if (keyName != Id(e.Parent!)) throw new McpException(Error);
                    if (keyName != "Schema") KinematicTree.CheckId(keyName, "ImageFile");
                }
            }

            foreach (var a in e.Attributes())
            {
                if (a.Name == "IsClonedByNode" && Identifier().IsMatch(a.Value) &&
                    e.Ancestors().Contains(machine.Element("Schema")!))
                {
                    KinematicClones.Donor(e);
                    continue;
                }
                if (KinematicLatheConnectors.IsConnectorAttribute(e, a)) continue;
                if (a.Name == "IsMechanismSelectorConnector" && a.Value == "True" && Type(e) == "TMachineNode" &&
                    e.Ancestors().Contains(machine.Element("Schema")!) &&
                    e.Elements("SCType").Count(child => Type(child) == "TCaseNode") == 1) continue;
                if (KinematicFloor.IsActivation(e, a)) continue;
                if (a.Name == "SelectorMehansismBaseIDs" && Type(e) == "TCaseNode" &&
                    e.Ancestors().Contains(machine.Element("Schema")!) &&
                    a.Value.Split(',').SequenceEqual(e.Elements("SCType").Where(child =>
                        KinematicEquipment.NativeFamily(Metadata(child, "MechanismType")) != null).Select(Id)))
                    continue;
                if ((a.Name == "IsMultiToolBlockNode" || a.Name == "IsToolBlockNode") &&
                    a.Value == "True" && Type(e) == "TMachineAxis" &&
                    e.Element("AxisType") == null && e.Ancestors().Contains(machine.Element("Schema")!)) continue;
                if (e.Name == "Group" && Type(e.Parent!) == "TMachineStateParameter" &&
                    e.Parent?.Parent == machine.Element("MachineStateParameters") &&
                    (string?)e.Attribute("IsClamp") == "True" &&
                    (a.Name == "IsClamp" || a.Name == "DefaultClampID" &&
                     int.TryParse(a.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int clampId) && clampId >= 0))
                    continue;
                if (a.Name == "DefaultValue" && key is "LineColor" or "TextColor" &&
                    Type(e) == "String" && e.Parent?.Parent is { } drawing && Id(drawing) == "DrawingDimensions" &&
                    Regex.IsMatch(a.Value, @"\A#[0-9A-Fa-f]{6}\z")) continue;
                if (a.Name == "VisToolHolderID" && e.Ancestors().Contains(machine.Element("Schema")!)) continue;
                if ((a.Name == "ClickThrough" && e.Name == "VisualProperties" ||
                     a.Name == "IsMachineEnclosure" && Type(e) == "TMachineNode") &&
                    bool.TryParse(a.Value, out _)) continue;
                if (e.Name == "ImageFile" && (a.Name == "DefaultValue" || a.Name == "CHFileName")) continue;
                if (a.Name.Namespace == XNamespace.None && StandardAttribute(a.Name.LocalName, a.Value)) continue;
                if (a.Name == "Caption" && a.Value == "[LinearUnits$]") continue;
                if (a.Name.Namespace != XNamespace.None || !Attributes.Contains(a.Name.LocalName) || !Literal().IsMatch(a.Value))
                    throw new McpException(Error);
            }
            string? nativeFamily = key is "MechanismType" or "MechanismFamily" && e.Parent != null
                ? KinematicEquipment.NativeFamily(Metadata(e.Parent, "MechanismType")) : null;
            bool nativeMount = nativeFamily != null && (nativeFamily == "StaticObject"
                ? Type(e.Parent!) == "TMachineNode" && e.Parent!.Ancestors().Contains(machine.Element("Schema")!)
                : KinematicChuckSettings.IsEquipmentMount(e.Parent!)) &&
                nativeFamily == Metadata(e.Parent!, "MechanismFamily") && Guid.TryParseExact(Metadata(e.Parent!, "MechanismGuid"), "D", out _) &&
                e.Parent!.Parent is { } selector && Type(selector) == "TCaseNode" &&
                ((string?)selector.Attribute("SelectorMehansismBaseIDs"))?.Split(',').Contains(Id(e.Parent)) == true;
            bool effectorMount = (key is "MechanismType" or "MechanismFamily") && e.Parent is { } effector &&
                KinematicRobotEffector.InRobotSelector(effector) && Metadata(effector, "MechanismFamily") == "EndEffector" &&
                Guid.TryParseExact(Metadata(effector, "MechanismGuid"), "D", out _) &&
                Metadata(effector, "MechanismType") == (KinematicRobotEffector.HasAxes(effector) ? "CompositeEndEffector" : "EndEffector");
            if (key == "MechanismType" && (string?)e.Attribute("DefaultValue") is not
                ("MillingMachine" or "LatheMillingMachine" or "SwissType2FBMachine") &&
                !((string?)e.Attribute("DefaultValue") == "MachineEquipment" && KinematicChuckSettings.IsEquipmentMount(e.Parent!)) && !nativeMount && !effectorMount ||
                key == "MechanismFamily" && (string?)e.Attribute("DefaultValue") != "CNCMachine" && !nativeMount && !effectorMount)
                throw new McpException(Error);
        }
        if (doc.DescendantNodes().OfType<XProcessingInstruction>().Any() || doc.DocumentType != null)
            throw new McpException(Error);
        if (type == "SwissLathe2ChannelTemplate" &&
            machine.Element("Schema")!.Descendants("AxisX1").SelectMany(e => e.Elements("ImageFile")).Count() != 1)
            throw new McpException(Error);
        return machine;

        static string? Metadata(XElement element, string id) =>
            element.Elements("SCType").Where(child => Id(child) == id).Take(2).ToArray() is [var field]
                ? (string?)field.Attribute("DefaultValue") : null;
    }

    private static bool StandardAttribute(string key, string value) => key switch
    {
        "Compact" or "Expanded" or "IsRadioEdit" or "IsStructural" => bool.TryParse(value, out _),
        "AxisIdx" or "Priotity" => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
        "InchDefaultValue" => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) &&
            double.IsFinite(result),
        "DimensionKind" => value is "Angular" or "Linear",
        "EnumPresenter" => value == "RobotBaseAxisSelector",
        "Parent" or "RadioEditValue" => value.Length <= 128 && PropertyReference().IsMatch(value),
        "Visible" => bool.TryParse(value, out _) || value.StartsWith('[') && KinematicStandard.SafeStockValue(key, value),
        _ => false
    };
}
