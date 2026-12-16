using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private const string VisualRotationId = "McpVisualRotation";
    private static readonly string[] VisualRotationAxes = ["R1", "R2", "R3"];

    internal static void ApplyRobotVisualRotation(XElement machine, XElement node, JsonElement rotation)
    {
        var matrix = RobotVisualMatrix(machine, node) ??
            throw VisualRotationError("expected an existing VisualProperties/VisMatrix on a robot node");
        if (rotation.ValueKind != JsonValueKind.Array || rotation.GetArrayLength() != 3)
            throw VisualRotationError("expected three FixedXYZ angles in degrees");

        var angles = new XElement("Rotation", KinematicSettings.Value("Convention", "FixedXYZ"));
        for (int i = 0; i < VisualRotationAxes.Length; i++)
        {
            string key = VisualRotationAxes[i];
            angles.Add(KinematicSettings.Value(key, TemplateNumber(rotation[i], "visualRotation." + key)));
        }
        var transform = new XElement("SCType", new XAttribute("ID", VisualRotationId),
            new XAttribute("Type", "TComplexTransformation3d"), angles);
        var existing = matrix.Elements().Where(e =>
            KinematicCollisions.Id(e).Equals(VisualRotationId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (existing.Length == 0) matrix.Add(transform);
        else if (existing is [var prior] && prior.Name == "SCType" &&
                 (string?)prior.Attribute("ID") == VisualRotationId &&
                 TemplateXmlType(prior) == "TComplexTransformation3d" &&
                 prior.Elements().ToArray() is [var priorAngles] && priorAngles.Name == "Rotation" &&
                 (string?)priorAngles.Element("Convention")?.Attribute("DefaultValue") == "FixedXYZ")
            prior.ReplaceWith(transform);
        else throw VisualRotationError("conflicting " + VisualRotationId);
    }

    private static XElement? RobotVisualMatrix(XElement machine, XElement node)
    {
        if (TemplateXmlType(machine) != "AbstractMachine" || !KinematicAssembly.IsRobot(machine) ||
            machine.Elements("Schema").ToArray() is not [var schema] ||
            !node.AncestorsAndSelf().Contains(schema) ||
            !node.AncestorsAndSelf().TakeWhile(e => e != schema).All(IsBranchElement) ||
            node.Attribute("IsFloor") != null || node.Attribute("IsClonedByNode") != null ||
            KinematicLatheConnectors.IsNativeConnector(node) ||
            Child(node, "VisualProperties") is not { } visual ||
            Child(visual, "VisMatrix") is not { } matrix ||
            matrix.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)) ||
            matrix.Attribute("DefaultValue") != null || matrix.Attribute("DefaultValueExpression") != null)
            return null;
        return matrix;

        static XElement? Child(XElement parent, string key) =>
            parent.Elements().Where(e => KinematicCollisions.Id(e).Equals(key, StringComparison.OrdinalIgnoreCase))
                .ToArray() is [var match] && KinematicCollisions.Id(match) == key &&
                (match.Name == key || match.Name == "SCType") ? match : null;
    }

    private static string? RobotVisualRotationTarget(XElement machine, XElement schema, XElement node)
    {
        if (RobotVisualMatrix(machine, node) == null) return null;
        if (node == schema) return "Schema";
        string path = string.Join('/', node.AncestorsAndSelf().TakeWhile(e => e != machine)
            .Reverse().Select(KinematicCollisions.Id));
        return BranchAtPath(schema, path) == node ? path : null;
    }

    private static McpException VisualRotationError(string reason) => new("KINEMATIC_VISUAL_ROTATION: " + reason);
}
