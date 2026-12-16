using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp;

internal static partial class KinematicStandard
{
    private const string AutonomousSwissPrefix = "Swiss/";

    private static bool IsExplicitSwiss(string id) =>
        id.StartsWith(AutonomousSwissPrefix, StringComparison.Ordinal) &&
        KinematicBuiltin.SwissLayouts.Contains(id[AutonomousSwissPrefix.Length..], StringComparer.Ordinal);

    private static JsonObject BuildExplicitSwiss(string layout, string name)
    {
        bool secondY = layout is "C" or "D";
        var nodes = SwissAxisNodes(layout, secondY, firstChannel: 1);
        var submachines = new JsonArray();
        Connect(1, "AxisX1", "MainSpindle", "Axis" + SwissFirstAddress(layout, "X1"), "Axis" + SwissFirstAddress(layout, "Y1"));
        Connect(2, secondY ? "AxisY2" : "Base", "SubSpindle",
            SwissX2MovesAlongX(layout) ? "AxisX2" : null,
            secondY ? "AxisY2" : layout == "A" ? "AxisX2" : null);
        return new JsonObject { ["name"] = name, ["group"] = "Swiss", ["nodes"] = nodes, ["submachines"] = submachines };

        void Connect(int channel, string carrier, string spindle, string? xAxis, string? yAxis)
        {
            string tool = "Tool" + channel;
            string zAxis = "AxisZ" + channel;
            nodes.Add(SwissSpindle(channel, channel == 1));
            var holder = new JsonObject { ["id"] = tool, ["parent"] = carrier, ["kind"] = "tool",
                ["channel"] = channel, ["number"] = channel, ["zAxis"] = zAxis };
            var setup = new JsonObject { ["id"] = "Setup" + channel, ["channel"] = channel,
                ["toolNode"] = tool, ["workpieceNode"] = spindle, ["zAxis"] = zAxis };
            if (xAxis != null)
            {
                holder["xAxis"] = xAxis;
                setup["xAxis"] = xAxis;
            }
            if (yAxis != null)
            {
                holder["yAxis"] = yAxis;
                setup["yAxis"] = yAxis;
            }
            nodes.Add(holder);
            submachines.Add(setup);
        }
    }

    private static JsonArray SwissAxisNodes(string layout, bool secondY, int firstChannel)
    {
        var nodes = new JsonArray(new JsonObject { ["id"] = "Base", ["kind"] = "base" });
        int secondChannel = firstChannel + 1;
        bool jsl = layout == "JSL";
        Axis("Z1", "Base", [0, 0, -1], firstChannel, 100);
        Axis("C1", "AxisZ1", [0, 0, 1], firstChannel, 360, rotary: true);
        Axis("Y1", "Base", jsl ? [1, 0, 0] : [0, 1, 0], firstChannel, jsl ? 40 : 30);
        Axis("X1", "AxisY1", jsl ? [0, 1, 0] : [1, 0, 0], firstChannel, jsl ? 30 : 40);
        Axis("X2", "Base", SwissX2MovesAlongX(layout) ? [1, 0, 0] : [0, 1, 0], secondChannel, 40);
        Axis("Z2", "AxisX2", [0, 0, -1], secondChannel, 100);
        Axis("C2", "AxisZ2", [0, 0, 1], secondChannel, 360, rotary: true, scale: -1);
        if (secondY)
            Axis("Y2", "Base", layout is "C" or "D" ? [0, 1, 0] : [1, 0, 0], secondChannel, 30);
        return nodes;

        void Axis(string role, string parent, int[] direction, int channel, int stroke, bool rotary = false, int scale = 1) =>
            nodes.Add(JsonSerializer.SerializeToNode(new { id = "Axis" + role, parent, kind = rotary ? "rotary" : "linear", direction,
                address = SwissFirstAddress(layout, role), channel, min = -stroke, max = stroke, scale }, AutonomousJson));
    }

    private static JsonObject SwissSpindle(int channel, bool main)
    {
        string axis = main ? "AxisC1" : "AxisC2";
        return JsonSerializer.SerializeToNode(new
        {
            id = main ? "MainSpindle" : "SubSpindle", parent = axis, kind = "workpiece", channel,
            number = main ? 1 : 2, spindleAxis = axis, holderType = main ? "LeftLatheSpindle" : "RightLatheSpindle",
            rotation = main ? new[] { 0, 0, 0 } : new[] { 180, 0, 0 }
        }, AutonomousJson)!.AsObject();
    }

    private static string SwissFirstAddress(string layout, string role) => (layout, role) switch
    {
        ("JSL", "X1") => "Y1",
        ("JSL", "Y1") => "X1",
        _ => role
    };

    private static bool SwissX2MovesAlongX(string layout) => layout is "B" or "D" or "JSL";
}
