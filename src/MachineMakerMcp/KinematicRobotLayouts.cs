using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class KinematicStandard
{
    // Only installed class IDs are accepted. Never turn a requested ID into a path.
    private static readonly Dictionary<string, string> Robots = new(StringComparer.Ordinal)
    {
        ["AbbRobotTemplate"] = "Robots/AbbTemplate.xml",
        ["AbbRobotTemplateToolX"] = "Robots/AbbTemplate.xml",
        ["AbbRobotTemplateWH"] = "Robots/AbbTemplate.xml",
        ["AuboRobotTemplate"] = "Robots/AuboTemplate.xml",
        ["AuboRobotTemplateWH"] = "Robots/AuboTemplate.xml",
        ["CloosRobotTemplate"] = "Robots/CloosTemplate.xml",
        ["ComauRobotTemplate"] = "Robots/ComauTemplate.xml",
        ["ComauRobotTemplateWH"] = "Robots/ComauTemplate.xml",
        ["DensoRobotTemplate"] = "Robots/DensoTemplate.xml",
        ["DensoRobotTemplateWH"] = "Robots/DensoTemplate.xml",
        ["EpsonRobotTemplate"] = "Robots/EpsonTemplate.xml",
        ["EpsonRobotTemplateWH"] = "Robots/EpsonTemplate.xml",
        ["EverRobotTemplate"] = "Robots/EverTemplate.xml",
        ["EverRobotTemplateWH"] = "Robots/EverTemplate.xml",
        ["FanucRobotTemplate"] = "Robots/FanucTemplate.xml",
        ["FanucRobotTemplateToolX"] = "Robots/FanucTemplate.xml",
        ["FanucRobotTemplateWH"] = "Robots/FanucTemplate.xml",
        ["FanucPaintRobotTemplate"] = "Robots/FanucTemplate.xml",
        ["HiwinRobotTemplate"] = "Robots/HiwinTemplate.xml",
        ["HyundaiRobotTemplate"] = "Robots/HyundaiTemplate.xml",
        ["KawasakiRobotTemplate"] = "Robots/KawasakiTemplate.xml",
        ["KawasakiRobotTemplateWH"] = "Robots/KawasakiTemplate.xml",
        ["KukaRobotTemplate"] = "Robots/KukaTemplate.xml",
        ["KukaRobotTemplateToolX"] = "Robots/KukaTemplate.xml",
        ["KukaRobotTemplateWH"] = "Robots/KukaTemplate.xml",
        ["KukaLBRiiwaRobotTemplate"] = "Robots/KukaTemplate.xml",
        ["ManutecRobotTemplate"] = "Robots/ManutecTemplate.xml",
        ["MitsubishiRobotTemplate"] = "Robots/MitsubishiTemplate.xml",
        ["Mitsubishi_v2_RobotTemplate"] = "Robots/MitsubishiTemplate.xml",
        ["MotomanRobotTemplate"] = "Robots/MotomanTemplate.xml",
        ["MotomanRobotTemplateL90_Uminus90"] = "Robots/MotomanTemplate.xml",
        ["MotomanRobotTemplateL90"] = "Robots/MotomanTemplate.xml",
        ["MotomanRobotTemplateEPXseries"] = "Robots/MotomanTemplate.xml",
        ["MotomanRobotTemplateWH"] = "Robots/MotomanTemplate.xml",
        ["MotomanRobotTemplateWHL90_Uminus90"] = "Robots/MotomanTemplate.xml",
        ["MotomanRobotTemplateWHL90"] = "Robots/MotomanTemplate.xml",
        ["NachiRobotTemplate"] = "Robots/NachiTemplate.xml",
        ["NachiRobotTemplateWH"] = "Robots/NachiTemplate.xml",
        ["PanasonicRobotTemplate"] = "Robots/PanasonicTemplate.xml",
        ["PanasonicRobotTemplateWH"] = "Robots/PanasonicTemplate.xml",
        ["StaubliRobotTemplate"] = "Robots/StaubliTemplate.xml",
        ["StaubliRobotTemplateWH"] = "Robots/StaubliTemplate.xml",
        ["SunLiFiaRobotTemplate"] = "Robots/SunLiFiaTemplate.xml",
        ["SunLiFiaRobotTemplateWH"] = "Robots/SunLiFiaTemplate.xml",
        ["ToshibaRobotTemplate"] = "Robots/ToshibaTemplate.xml",
        ["UniversalRobotTemplate"] = "Robots/UniversalTemplate.xml",
    };

    private static IEnumerable<string> ScaleConflicts(XElement machine) =>
        machine.Descendants("SCType").Where(n => n.Elements("Scale").Skip(1).Any(e =>
            !XNode.DeepEquals(n.Element("Scale"), e))).Select(n => KinematicCollisions.Id(n) + ".Scale");

    private static bool HasScaleConflict(XElement machine) => ScaleConflicts(machine).Any();

    private static bool IsExternalRobotTool(string type) =>
        type.StartsWith('T') && type.EndsWith("ExternalTool", StringComparison.Ordinal) &&
        Robots.Values.Any(file => string.Equals(type, "T" + Path.GetFileNameWithoutExtension(file)[..^8] +
            "ExternalTool", StringComparison.OrdinalIgnoreCase));

    private static bool IsRobotMember(string name) => name is "AnglesInDegrees" or "BaseCS" or
        "CDIgnoreList" or "CollisionPair" or "Convention" or "DesignTimeAxisValue" or "DesignTimeValue" or
        "ExternalTools" or "IsParallelJoints23" or "Joint3LimitUpdateMode" or "Node1" or "Node2" or
        "NodeID" or "OrtX" or "OrtY" or "OrtZ" or "R1" or "R2" or "R3" or "Rotation" or "Translation" or
        "VisMatrix" or "WithChildren" || IsExternalRobotTool(name);

    // Arithmetic in the installed robot declarations includes colour fractions and quaternion normalization.
    private static bool RobotRatio(string key, string value) =>
        key == "DefaultValue" && value.Contains('/') && !value.Contains("..") &&
        (System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[0-9]{1,3}/255\z") ||
         value.Contains('[') && !System.Text.RegularExpressions.Regex.IsMatch(value, @"(?<!\])/|/(?!\[L\]|(?:sin|tan)\(\[MachineDimensions\.)")) &&
        !FileLiteral.IsMatch(value) && SafeStockValue(key, value.Replace('/', '*'));

    internal static bool IsWorkpieceRobot(string id) =>
        IsRobotLayout(id) && id.Contains("RobotTemplateWH", StringComparison.Ordinal);

    private static object StandaloneRobotProfiles()
    {
        var native = RobotTcpWorker.ProfileIds.ToHashSet(StringComparer.Ordinal);
        return native.Concat(Robots.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(id =>
        {
            bool workpiece = IsWorkpieceRobot(id);
            bool panel = native.Contains(id) && !workpiece;
            return new
            {
                id, tool = "generate_robot_layout", selection = "robotProfile", measuredGeometryRequired = true,
                mode = workpiece ? "workpieceOnFlange" : panel ? "nativeTcp" : "measuredTcp",
                requiredSetup = workpiece ? new[] { "joints", "flange", "workpieceOnFlange.measuredFrame", "fixedTool.measuredFrame" } :
                    panel ? new[] { "joints", "flange" } : new[] { "joints", "flange", "nativeTcp.measuredFrame" }
            };
        }).ToArray();
    }

    internal static bool IsRobotLayout(string id) => Robots.ContainsKey(id);
    internal static bool CanResolve(string id) => Resources.ContainsKey(id) || IsRobotLayout(id);

    private static (XElement Machine, string Hash) ReadRobot(string id, string file, string? expectedHash)
    {
        var (parent, parentHash) = Read("AbstractArticulatedRobot");
        var (child, childHash) = ReadDeclaration(file, id, "AbstractArticulatedRobot");
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(parentHash + ":" + childHash)));
        if (expectedHash != null && !string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new McpException("KINEMATIC_STANDARD_HASH");
        return (ComposeRobot(parent, child), hash);
    }

    internal static XElement ComposeRobot(XElement parent, XElement child)
    {
        if (AttributeName(parent, "ID") != "AbstractArticulatedRobot" ||
            TypeName(child) != "AbstractArticulatedRobot" || AttributeName(child, "ID") is not { } id ||
            !IsRobotLayout(id) || parent.Parent == null) throw new McpException(Invalid);
        var collection = new XElement(parent.Parent);
        var merged = collection.Elements("SCType").Single(e => (string?)e.Attribute("ID") == "AbstractArticulatedRobot");
        merged.SetAttributeValue("ID", id);
        // Keep the generic declarations in scope for the inherited property catalogue.
        foreach (var member in child.Elements())
        {
            if (member.Name == "Image" || member.Name == "Icon" || member.Name == "SPPFile") continue;
            var copy = new XElement(member);
            foreach (var field in copy.DescendantsAndSelf().Where(e => TypeName(e) == "FileName").ToArray())
            {
                if (AttributeName(field, "ID") != "ImageFileName" || field.HasElements) throw Unsupported(field);
                field.SetAttributeValue("DefaultValue", "");
            }
            Overlay(merged, copy);
        }
        return merged;
    }
}
