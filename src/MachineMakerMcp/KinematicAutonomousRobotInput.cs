using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    internal static void ValidateAutonomousRobotInput(KinematicTree tree, XDocument xml, JsonElement? input)
    {
        if (!input.HasValue) return;
        // Match preview's robot group and drive constraints before checking panel addresses.
        _ = new RobotCommands(tree, xml, input);
        if (IsInternalInput(input.Value)) return;

        var home = tree.Nodes.Where(node => node.Address != null)
            .ToDictionary(node => node.Address!, node => node.Home, StringComparer.OrdinalIgnoreCase);
        var frames = new TemplateFrames(xml.Root!.Element("SCType")!, default);
        // Home angles already use internal coordinates. This validates the panel
        // mapping without treating the same numeric positions as panel commands.
        frames.ConvertJointCoordinates(input.Value, JsonSerializer.SerializeToElement(home), "internalToPanel");
    }
}
