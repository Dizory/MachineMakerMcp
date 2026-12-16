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
        var nodes = new JsonArray();
        var submachines = new JsonArray();
        Add(new { id = "Base", kind = "base" });
        Axis("Z1", "Base", [0, 0, -1], 1, 100);
        Axis("C1", "AxisZ1", [0, 0, 1], 1, 360, rotary: true);
        bool jsl = layout == "JSL";
        string xRole = jsl ? "Y1" : "X1";
        string yRole = jsl ? "X1" : "Y1";
        Axis("Y1", "Base", jsl ? [1, 0, 0] : [0, 1, 0], 1, jsl ? 40 : 30, address: yRole);
        Axis("X1", "AxisY1", jsl ? [0, 1, 0] : [1, 0, 0], 1, jsl ? 30 : 40, address: xRole);

        bool secondY = layout is "C" or "D";
        Axis("X2", "Base", layout is "B" or "D" or "JSL" ? [1, 0, 0] : [0, 1, 0], 2, 40);
        Axis("Z2", "AxisX2", [0, 0, -1], 2, 100);
        Axis("C2", "AxisZ2", [0, 0, 1], 2, 360, rotary: true, scale: -1);
        if (secondY) Axis("Y2", "Base", [0, 1, 0], 2, 30);

        Connect(1, "AxisX1", "MainSpindle", "Axis" + xRole, "Axis" + yRole);
        Connect(2, secondY ? "AxisY2" : "Base", "SubSpindle",
            layout is "B" or "D" or "JSL" ? "AxisX2" : null,
            secondY ? "AxisY2" : layout == "A" ? "AxisX2" : null);
        return new JsonObject { ["name"] = name, ["group"] = "Swiss", ["nodes"] = nodes, ["submachines"] = submachines };

        void Add(object spec) => nodes.Add(JsonSerializer.SerializeToNode(spec, AutonomousJson));

        void Axis(string role, string parent, int[] direction, int channel, int stroke,
            bool rotary = false, int scale = 1, string? address = null) =>
            Add(new { id = "Axis" + role, parent, kind = rotary ? "rotary" : "linear", direction,
                address = address ?? role, channel, min = -stroke, max = stroke, scale });

        void Connect(int channel, string carrier, string spindle, string? xAxis, string? yAxis)
        {
            string tool = "Tool" + channel;
            string zAxis = "AxisZ" + channel;
            Add(new { id = spindle, parent = "AxisC" + channel, kind = "workpiece", channel,
                number = channel, spindleAxis = "AxisC" + channel,
                holderType = channel == 1 ? "LeftLatheSpindle" : "RightLatheSpindle",
                rotation = channel == 1 ? new[] { 0, 0, 0 } : new[] { 180, 0, 0 } });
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
}
