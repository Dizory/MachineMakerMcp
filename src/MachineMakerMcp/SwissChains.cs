using System.Text.Json.Serialization;

namespace MachineMakerMcp;

// Identities describe a single readback. They need not survive another load.
internal sealed record SwissChainNode(string Guid, string Role, string? Axis, string Connection,
    int? HolderNumber, SwissJoint? Joint);

internal sealed record SwissJoint(string Units, double Min, double Max, bool LimitsEnabled, double Home,
    double Design, double Scale, bool Inverted, string Control, double[] DirectionInBaseAtHome);

internal sealed record SwissChains(SwissChainNode[] Lathe7, SwissChainNode[] Axial11,
    SwissChainNode[] MainSpindle, SwissChainNode[] SubSpindle,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    SwissChainNode[]? Y2 = null)
{
    internal static SwissChains FromBuiltIn(IEnumerable<KinematicNode> axes, IReadOnlyDictionary<string, double[]> poses,
        SwissNative.Holder turn, SwissNative.Holder axial, bool includeY2)
    {
        var branches = new Dictionary<string, SwissChainNode[]>(StringComparer.Ordinal)
        {
            ["Schema"] = [Fixed("Base", connection: "Unset")]
        };
        foreach (var node in axes.Where(node => node.Address != null))
        {
            bool rotary = node.Kind == "rotary";
            var parent = poses[node.Parent!];
            var direction = node.Direction;
            double sign = Math.Sign(node.Scale);
            var axis = new double[3];
            for (int i = 0; i < axis.Length; i++)
                axis[i] = sign * (parent[4 * i] * direction[0] + parent[4 * i + 1] * direction[1] +
                    parent[4 * i + 2] * direction[2]);
            var joint = new SwissJoint(rotary ? "deg" : "mm", node.Min, node.Max, true, node.Home, node.Design,
                Math.Abs(node.Scale), node.Scale < 0, node.Control == "CNC" ? "Continues" : node.Control, axis);
            string role = node.Address!;
            var info = new SwissChainNode(Guid.NewGuid().ToString(), role, role, rotary ? "Rotary" : "Linear", null, joint);
            branches.Add(node.Id, [.. branches[node.Parent!], info]);
        }
        return new(
            [.. branches["AxisX1"], Fixed(turn.Block), Fixed("ToolHolder", turn.Number)],
            [.. branches["AxisB"], Fixed(axial.Block), Fixed("ToolHolder", axial.Number)],
            [.. branches["AxisC1"], Fixed("MainSpindle")],
            [.. branches["AxisC2"], Fixed("SubSpindle")],
            includeY2 ? branches["AxisY2"] : null);

        static SwissChainNode Fixed(string role, int? number = null, string connection = "Fixed") =>
            new(Guid.NewGuid().ToString(), role, null, connection, number, null);
    }
}
