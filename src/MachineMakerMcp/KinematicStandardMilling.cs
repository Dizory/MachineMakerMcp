using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class KinematicStandard
{
    private static readonly HashSet<string> MillingElements = new(StringComparer.Ordinal)
    {
        "Schema", "MachineStateParameters", "SCType", "Group", "Address", "Min", "Max",
        "AxisType", "Direction", "Matrix", "ParameterName", "Scale", "VisualProperties",
        "IsTransparent", "Transparence", "X", "Y", "Z"
    };

    private static readonly HashSet<string> MillingTypes = new(StringComparer.Ordinal)
    {
        "TMachineNode", "TMachineAxis", "TToolAxisX", "TToolAxisY", "TToolAxisZ",
        "TWorkpieceHolderNode", "TMillToolHolder", "TMachineStateParameter", "TAxisXPosition",
        "TAxisYPosition", "TAxisZPosition", "TRotateX", "TRotateY", "TRotateZ",
        "TTranslateX", "TTranslateY", "TTranslateZ"
    };

    private static (XElement Machine, string Hash) ReadMillingLayout(string id, string? expectedHash = null)
    {
        const string hash = MillingResources.ExtensionsHash;
        if (expectedHash != null && !string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new McpException("KINEMATIC_STANDARD_HASH");
        try
        {
            string root = MachineTools.Root;
            if (!Path.IsPathFullyQualified(root) || Path.GetFullPath(root).StartsWith(@"\\", StringComparison.Ordinal))
                throw new McpException("KINEMATIC_STANDARD_RESOURCE");
            string source = MillingResources.LoadKinematicExtensions(root);
            var doc = OsdTools.LoadDraftXml(Encoding.UTF8.GetBytes(source));
            if (doc.Root is not { } collection || collection.Name != "SCCollection" ||
                collection.Elements("SCType").Where(n => (string?)n.Attribute("ID") == id).ToArray() is not [var template] ||
                TypeName(template) != "AbstractMachine") throw new McpException(Invalid);
            return (template, hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException or InvalidDataException)
        {
            throw new McpException("KINEMATIC_STANDARD_RESOURCE");
        }
    }

    private static XDocument BuildMillingLayout(string id, string sha256, string name, string machineId, Guid guid,
        JsonElement images) =>
        ProjectMillingLayout(ReadMillingLayout(id, sha256).Machine, name, machineId, guid, images);

    internal static XDocument ProjectMillingLayout(XElement template, string name, string machineId, Guid guid,
        JsonElement images)
    {
        var schema = MillingField(Part(template, "Schema"));
        var state = MillingField(Part(template, "MachineStateParameters"));
        var group = MillingField(Part(template, "Group"));
        // Make the inherited coordinate keys explicit for address lookup, branch
        // edits, submachine rules and duplicate checks. Preserve the stock types.
        foreach (var axis in state.Elements())
            if (TypeName(axis) is "TAxisXPosition" or "TAxisYPosition" or "TAxisZPosition" &&
                axis.Element("Address") == null)
                axis.AddFirst(Literal("Address", TypeName(axis)![5].ToString()));
        foreach (var node in schema.Descendants("SCType"))
            if (TypeName(node) is "TToolAxisX" or "TToolAxisY" or "TToolAxisZ")
            {
                if (node.Element("ParameterName") == null)
                    node.AddFirst(Literal("ParameterName", "Axis" + TypeName(node)![^1] + "Pos"));
                if (node.Element("AxisType") == null) node.AddFirst(Literal("AxisType", "Linear"));
            }
        if ((string?)group.Attribute("DefaultValue") != "Milling") throw new McpException(Invalid);
        schema.AddFirst(Meta("MechanismFamily", "CNCMachine"), Meta("MechanismType", "MillingMachine"),
            Meta("MechanismGuid", guid.ToString("D")));
        var machine = new XElement("SCType", new XAttribute("ID", machineId), new XAttribute("Type", "AbstractMachine"),
            new XAttribute("Enabled", "True"), new XAttribute("Caption", name),
            Literal("GUID", guid.ToString("B")), Literal("Name", name), group, state, schema);

        BindMillingImages(schema, images);
        return new XDocument(new XElement("SCCollection", new XAttribute("ID", ""), machine));

        static XElement Meta(string id, string value) =>
            new("SCType", new XAttribute("ID", id), new XAttribute("Type", "String"),
                new XAttribute("Enabled", "False"), new XAttribute("DefaultValue", value));
    }

    internal static void BindMillingImages(XElement schema, JsonElement images)
    {
        if (images.ValueKind != JsonValueKind.Object) throw new McpException("KINEMATIC_TEMPLATE_IMAGES");
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nodes = Nodes(schema).ToLookup(KinematicCollisions.Id, StringComparer.Ordinal);
        foreach (var image in images.EnumerateObject())
        {
            if (!supplied.Add(image.Name)) throw new McpException("KINEMATIC_STANDARD_IMAGE");
            var target = image.Name == "Schema" ? schema :
                nodes[image.Name].ToArray() is [var node] && !IsHolder(node) ? node :
                    throw new McpException("KINEMATIC_STANDARD_IMAGE");
            if (target.Element("ImageFile") == null) target.Add(Literal("ImageFile", ""));
        }
    }

    private static XElement MillingField(XElement source)
    {
        if (source.Name.Namespace != XNamespace.None || !MillingElements.Contains(source.Name.LocalName) ||
            source.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value)))
            throw new McpException(Invalid);
        var field = new XElement(source.Name);
        if (source.Name == "SCType")
        {
            if (AttributeName(source, "ID") is not { } id || TypeName(source) is not { } type ||
                !MillingTypes.Contains(type)) throw new McpException(Invalid);
            field.Add(new XAttribute("ID", id), new XAttribute("Type", type));
            if (OsdTools.IsBranchElement(field)) field.SetAttributeValue("Caption", id);
        }
        foreach (var attribute in source.Attributes())
        {
            if (attribute.Name.Namespace != XNamespace.None) throw new McpException(Invalid);
            switch (attribute.Name.LocalName)
            {
                case "ID" or "Type" or "type" or "Caption" when source.Name == "SCType":
                    break;
                case "DefaultValue" when Identifier(attribute.Value) ||
                    double.TryParse(attribute.Value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double numeric) && double.IsFinite(numeric):
                    field.Add(new XAttribute(attribute));
                    break;
                case "ClickThrough" when source.Name == "VisualProperties" && bool.TryParse(attribute.Value, out _):
                case "IsMachineEnclosure" when source.Name == "SCType" && bool.TryParse(attribute.Value, out _):
                    field.Add(new XAttribute(attribute));
                    break;
                default:
                    throw new McpException(Invalid);
            }
        }
        field.Add(source.Elements().Select(MillingField));
        return field;
    }
}
