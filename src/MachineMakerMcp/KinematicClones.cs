using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicClones
{
    private const string CenterWrapper = "CloneDuplicationCenterWrapper";
    private static readonly string[] HolderReferenceFields = ["ToolAxisID", "XAxisID", "YAxisID", "ZAxisID"];

    internal static void Apply(XElement schema, XElement source, IReadOnlyDictionary<string, JsonElement> fields,
        IReadOnlySet<string> retired)
    {
        if (source == schema || source.Parent == null || !source.Ancestors().Contains(schema) ||
            source.AncestorsAndSelf().Any(node => Id(node) == CenterWrapper))
            throw Error("clone requires a static branch or holder");

        var (center, direction) = ReadCenter(source, fields["center"]);
        var sourceFrame = ReadFrame(source);
        var prototype = new XElement(source);
        prototype.Descendants().Where(node => Id(node) == CenterWrapper).Remove();
        var prototypeNodes = BranchNodes(prototype);
        if (prototypeNodes.Length == 0 || prototypeNodes[0] != prototype || prototypeNodes.Any(node => !Supported(node)))
            throw Error("only ordinary static frames and holders can be cloned");
        var count = fields["count"];
        if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out int copies) ||
            copies < 1 || copies > 512 / prototypeNodes.Length)
            throw Error("expected 1 to 512 copied branch nodes per edit");

        var usedIds = schema.DescendantsAndSelf().Where(node => node == schema || OsdTools.IsBranchElement(node))
            .Select(Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        usedIds.UnionWith(retired);
        var originalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in prototypeNodes)
            if (!originalIds.Add(Id(node))) throw Error("ambiguous source ID " + Id(node));
        var usedNumbers = new HashSet<int>();
        foreach (var number in schema.Descendants().Where(IsTool).SelectMany(NumberFields))
            if (int.TryParse(Value(number), NumberStyles.None, CultureInfo.InvariantCulture, out int used) && used > 0)
                usedNumbers.Add(used);
        int nextNumber = 1;
        var staged = new List<XElement>(copies);

        for (int copy = 1; copy <= copies; copy++)
        {
            string suffix = "_" + copy.ToString(CultureInfo.InvariantCulture);
            var ids = prototypeNodes.ToDictionary(Id, node => CloneId(node, suffix), StringComparer.Ordinal);
            foreach (string id in ids.Values)
            {
                KinematicTree.CheckId(id, "edits.clone");
                if (!usedIds.Add(id)) throw Error("duplicate or retired node " + id);
            }
            var clone = new XElement(prototype);
            foreach (var node in BranchNodes(clone))
            {
                string originalId = Id(node);
                string id = ids[originalId];
                SetId(node, id);
                node.SetAttributeValue("Caption", ((string?)node.Attribute("Caption") ?? originalId) + suffix);
                if (node.Elements("ImageFile").ToArray() is [var image])
                {
                    if (!string.IsNullOrEmpty(Value(image))) image.SetAttributeValue("DefaultValue", $@"Images\{id}.osd");
                    image.Attribute("CHFileName")?.Remove();
                }
                if (IsTool(node) && NumberFields(node).ToArray() is { Length: > 0 } numbers)
                {
                    while (!usedNumbers.Add(nextNumber)) nextNumber++;
                    foreach (var number in numbers) number.SetAttributeValue("DefaultValue", nextNumber);
                }
            }
            foreach (var field in clone.Descendants().Where(node => HolderReferenceFields.Contains(Id(node))))
                if (Value(field) is { } reference && ids.TryGetValue(reference, out var mapped))
                    field.SetAttributeValue("DefaultValue", mapped);

            foreach (var link in clone.Descendants().Attributes("VisToolHolderID"))
                if (ids.TryGetValue(link.Value, out string? target)) link.Value = target;

            var turn = KinematicPoses.JointMatrix(sourceFrame with
                { Kind = "rotary", Direction = direction, Origin = [0, 0, 0] }, 360d * copy / (copies + 1), false);
            // Moving the pivot parallel to its axis leaves the rotation unchanged.
            // MM19 adds the projection of the prototype origin onto the same axis.
            for (int i = 0; i < 3; i++)
                turn[4 * i + 3] = center[i] - (turn[4 * i] * center[0] + turn[4 * i + 1] * center[1] + turn[4 * i + 2] * center[2]);
            var pose = KinematicPoses.Multiply(turn, KinematicPoses.JointMatrix(sourceFrame, 0, false));
            clone.Elements("Matrix").Remove();
            var matrix = WriteFrame(pose);
            if (matrix.HasElements) clone.AddFirst(matrix);
            staged.Add(clone);
        }

        source.AddAfterSelf(staged);
    }

    private static XElement[] BranchNodes(XElement root) =>
        root.DescendantsAndSelf().Where(OsdTools.IsBranchElement).ToArray();

    private static bool Supported(XElement node)
    {
        if (KinematicTemplateEditor.Type(node) is not ("TMachineNode" or "TMachineAxis" or
            "TWorkpieceHolderNode" or "TToolHolderNode" or "TMillToolHolder" or "TLatheCutterHolder" or "TCutter6DToolHolder"))
            return false;
        return !node.Attributes().Any(attribute => attribute.Name.LocalName is
            "IsFloor" or "IsClonedByNode" or "IsClonable" ||
            attribute.Name.LocalName.EndsWith("Connector", StringComparison.Ordinal) ||
            attribute.Name.LocalName.EndsWith("ConnectorNode", StringComparison.Ordinal)) &&
            !node.Elements().Any(child => Id(child) is "MechanismGuid" or "MechanismType" ||
                Id(child) == "AxisType" && Value(child) is not (null or "" or "Fixed") ||
                Id(child) == "ParameterName" && !string.IsNullOrEmpty(Value(child))) &&
            node.Elements("ImageFile").Take(2).Count() <= 1;
    }

    private static string CloneId(XElement node, string suffix)
    {
        string id = Id(node);
        return KinematicTemplateEditor.Type(node) == "TMachineNode" &&
            node.Elements().Where(e => KinematicTemplateEditor.Type(e) == "TWorkpieceHolderNode").ToArray() is [var holder] &&
            id == Id(holder) + "WorkpieceWrapper" ? Id(holder) + suffix + "WorkpieceWrapper" : id + suffix;
    }

    private static (double[] Center, double[] Direction) ReadCenter(XElement source, JsonElement supplied)
    {
        double[] origin = [0, 0, 0], rotation = [0, 0, 0];
        if (supplied.ValueKind != JsonValueKind.Undefined)
        {
            var fields = KinematicTree.Fields(supplied, "edits.clone.center", "origin", "rotation");
            origin = KinematicSettings.Point("origin", fields["origin"]).Elements()
                .Select(element => (double)element.Attribute("DefaultValue")!).ToArray();
            rotation = KinematicSettings.Point("rotation", fields["rotation"]).Elements()
                .Select(element => (double)element.Attribute("DefaultValue")!).ToArray();
        }
        else if (Field(source, CenterWrapper) is { } wrapper)
        {
            var frame = Field(wrapper, "CloneDuplicationCenter") ?? throw Error("missing CloneDuplicationCenter");
            if (KinematicTemplateEditor.Type(frame) != "TComplexTransformation3d")
                throw Error("invalid CloneDuplicationCenter");
            var translation = Field(frame, "Translation");
            var angles = Field(frame, "Rotation");
            if (angles != null && Field(angles, "Convention") is { } convention &&
                Value(convention) is not ("FixedXYZ" or "EulerXYZ"))
                throw Error("clone center requires XYZ rotation");
            for (int i = 0; i < 3; i++)
            {
                origin[i] = ReadOptional(translation, "XYZ"[i].ToString());
                rotation[i] = ReadOptional(angles, "R" + (i + 1).ToString(CultureInfo.InvariantCulture));
            }
            // MM19 loads the stored triplet through its legacy Z-X-Y Euler
            // reader despite the FixedXYZ label. A Z turn leaves local +Z fixed.
            var (sinX, cosX) = Math.SinCos(Math.IEEERemainder(rotation[0], 360) * (Math.PI / 180));
            var (sinY, cosY) = Math.SinCos(Math.IEEERemainder(rotation[1], 360) * (Math.PI / 180));
            return (origin, [sinY * cosX, -sinX, cosY * cosX]);
        }

        var matrix = KinematicPoses.Orientation(Frame(origin, rotation));
        return (origin, [matrix[2], matrix[6], matrix[10]]);
    }

    private static KinematicNode ReadFrame(XElement source)
    {
        var origin = new double[3];
        var rotation = new double[3];
        if (Field(source, "Matrix") is { } matrix)
        {
            foreach (var transform in matrix.Elements())
            {
                string type = KinematicTemplateEditor.Type(transform) ?? "";
                if (type is not ("TRotateX" or "TRotateY" or "TRotateZ" or "TTranslateX" or "TTranslateY" or "TTranslateZ"))
                    throw Error("expected literal XYZ transforms in the source frame");
                var target = type.StartsWith("TRotate", StringComparison.Ordinal) ? rotation : origin;
                target[type[^1] - 'X'] += Literal(transform);
            }
        }
        return Frame(origin, rotation);
    }

    private static KinematicNode Frame(double[] origin, double[] rotation) =>
        new("", null, "fixed", origin, [0, 0, 1], null, 0, 0, 0, 0, "CNC", 0, 0, null) { Rotation = rotation };

    private static XElement WriteFrame(double[] m)
    {
        double cosY = double.Hypot(m[0], m[4]);
        var angles = new[]
        {
            cosY > 1e-12 ? Math.Atan2(m[9], m[10]) : Math.Atan2(-m[6], m[5]),
            Math.Atan2(-m[8], cosY),
            cosY > 1e-12 ? Math.Atan2(m[4], m[0]) : 0
        };
        var matrix = new XElement("Matrix");
        for (int i = 0; i < 3; i++) Add("TRotate" + "XYZ"[i], angles[i] * (180 / Math.PI));
        for (int i = 0; i < 3; i++) Add("TTranslate" + "XYZ"[i], m[4 * i + 3]);
        return matrix;

        void Add(string type, double value)
        {
            if (!float.IsFinite((float)value)) throw Error("clone frame exceeds the MachineCore range");
            if (value != 0) matrix.Add(new XElement("SCType", new XAttribute("ID", "T" + (matrix.Elements().Count() + 1)),
                new XAttribute("Type", type), new XAttribute("DefaultValue", value)));
        }
    }

    private static double ReadOptional(XElement? parent, string key) =>
        parent != null && Field(parent, key) is { } field ? Literal(field) : 0;

    private static double Literal(XElement field) =>
        !field.HasElements && double.TryParse(Value(field), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) &&
        float.IsFinite((float)value) ? value : throw Error("expected a finite numeric value in " + Id(field));

    private static XElement? Field(XElement node, string key) => node.Elements().Where(child => Id(child) == key).ToArray() switch
    {
        [] => null,
        [var field] => field,
        _ => throw Error("ambiguous " + key)
    };

    private static bool IsTool(XElement node) => KinematicTemplateEditor.Type(node) is
        "TToolHolderNode" or "TMillToolHolder" or "TLatheCutterHolder" or "TCutter6DToolHolder";

    private static IEnumerable<XElement> NumberFields(XElement node) =>
        node.Elements().Where(field => Id(field) is "ToolNumber" or "N");

    private static void SetId(XElement node, string id)
    {
        if (node.Attribute("ID") != null) node.SetAttributeValue("ID", id);
        else node.Name = id;
    }

    private static string Id(XElement node) => KinematicCollisions.Id(node);
    private static string? Value(XElement node) => (string?)node.Attribute("DefaultValue");
    private static McpException Error(string reason) => new("KINEMATIC_TEMPLATE_CLONE: " + reason);
}
