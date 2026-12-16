using System.Xml.Linq;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private static string? RailCoordinate(string path) => path switch
    {
        "Schema/Rails1" => "X",
        "Schema/Rails1/Rails2" => "Y",
        "Schema/Rails1/Rails2/Rails3" => "Z",
        _ => null
    };

    private static void BindRobotRail(XElement machine, XElement state, XElement rail, string parameter)
    {
        string path = string.Join('/', rail.AncestorsAndSelf().TakeWhile(e => e != machine)
            .Reverse().Select(KinematicCollisions.Id));
        if (!KinematicAssembly.IsRobot(machine) || RailCoordinate(path) == null ||
            TemplateXmlType(rail) != "TMachineAxis" || (string?)TemplateChild(rail, "AxisType").Attribute("DefaultValue") != "Linear" ||
            rail.Elements().Any(e => KinematicCollisions.Id(e) == "ParameterName") ||
            parameter is not ("ExtAxis1Pos" or "ExtAxis2Pos" or "ExtAxis3Pos" or "ExtAxis4Pos" or "ExtAxis5Pos" or "ExtAxis6Pos"))
            throw PreviewError("bindRail requires an unbound robot rail and an external axis parameter");
        var target = TemplateChild(state, parameter);
        var enabled = TemplateChild(target, "Enabled");
        if (TemplateXmlType(target) != "TMachineStateParameter" ||
            (string?)enabled.Attribute("DefaultValue") != "False" ||
            (string?)TemplateChild(target, "Address").Attribute("DefaultValue") is not { Length: > 0 } address ||
            state.Elements().Count(e => string.Equals((string?)e.Element("Address")?.Attribute("DefaultValue"),
                address, StringComparison.OrdinalIgnoreCase)) != 1 ||
            machine.Descendants().Any(e => KinematicCollisions.Id(e) is "ParameterName" or "SpindleParamID" &&
                string.Equals((string?)e.Attribute("DefaultValue"), parameter, StringComparison.OrdinalIgnoreCase)))
            throw PreviewError("external axis is not free at " + parameter);
        SetTemplateLiteral(enabled, "True");
        rail.AddFirst(KinematicSettings.Value("ParameterName", parameter));
    }

    private sealed partial class TemplateFrames
    {
        // Disabled, hidden coordinate placeholders are siblings of the actual rails.
        // In stock templates AxisZ can have no Direction at all.
        private bool DisabledRobotCoordinate(XElement source, string path, string? parameter)
        {
            if (!isRobot || path is not ("Schema/AxisX" or "Schema/AxisY" or "Schema/AxisZ") ||
                parameter != path[7..] + "Pos" || source.Elements().Any(IsBranchElement) ||
                Child(source, "ImageFile") != null || Child(source, "VisualProperties") is not { } visual ||
                Text(visual, "Visible") != "False" || parameters[parameter].Take(2).ToArray() is not [var axis])
                return false;
            return Text(axis, "Enabled") == "False" && Text(axis, "Address") == path[7..];
        }

        private KinematicNode? RobotRail(XElement source, string path, KinematicNode node)
        {
            if (!isRobot)
                return null;

            // Unbound rails use local preview coordinates and the default LinearConnection range.
            string? address = RailCoordinate(path);
            if (address == null || Child(source, "Direction") is not { } directionField ||
                Number(source, "Scale", 1) != 1 || Number(source, "Channel", 0) != 0)
                return null;

            double[] direction = Vector(directionField, "X", "Y", "Z");
            for (int i = 0; i < direction.Length; i++)
                if (direction[i] != (i == address[0] - 'X' ? 1 : 0))
                    return null;

            return node with { Kind = "linear", Address = address, Direction = direction, Min = 0, Max = 1000 };
        }
    }
}
