using System.Text.Json.Serialization;

namespace MachineMakerMcp;

// Identities describe a single restored mechanism. They need not survive another load.
internal sealed record SwissChainNode(string Guid, string Role, string? Axis, string Connection,
    int? HolderNumber, SwissJoint? Joint);

internal sealed record SwissJoint(string Units, double Min, double Max, bool LimitsEnabled, double Home,
    double Design, double Scale, bool Inverted, string Control, double[] DirectionInBaseAtHome);

internal sealed record SwissChains(SwissChainNode[] Lathe7, SwissChainNode[] Axial11,
    SwissChainNode[] MainSpindle, SwissChainNode[] SubSpindle,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    SwissChainNode[]? Y2 = null)
{
    internal static SwissChains Read(object mechanism, object turn, object axial, object? y2)
    {
        dynamic machine = mechanism;
        var identities = new HashSet<Guid>();
        var known = new Dictionary<object, SwissChainNode>(ReferenceEqualityComparer.Instance);
        object root = machine.BaseNode;
        dynamic basis = machine.GetNodeRealWorldD(machine.BaseNode, null);

        SwissJoint ReadJoint(dynamic node, bool rotary)
        {
            dynamic joint = node.GetIncomingMovableConnection();
            dynamic world = machine.GetNodeRealWorldD(node, null);
            // MachineCore applies rotary displacement about local Z. DirectionD is used only for translation.
            double[] local = rotary ? [0, 0, 1] : [joint.DirectionD.X, joint.DirectionD.Y, joint.DirectionD.Z];
            double scale = node.AxisParameters.Scale;
            bool inverted = joint.IsInverted;
            double sign = Math.Sign(scale) * (inverted ? -1 : 1);
            var direction = new double[3];
            for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
            for (int k = 0; k < 3; k++)
                direction[i] += (double)basis[k, i] * (double)world[k, j] * local[j] * sign;
            if (!(Math.Abs(direction.Sum(v => v * v) - 1) <= 1e-8))
                throw new InvalidDataException("SWISS_AXIS_READBACK_FAILED");
            return new(rotary ? "deg" : "mm", joint.Min, joint.Max, joint.IsLimitsEnabled, joint.Home,
                joint.DesignTimeValue, scale, inverted, node.AxisParameters.Control.ToString(), direction);
        }

        SwissChainNode[] Trace(object endpoint, int? holderNumber = null)
        {
            var path = new List<SwissChainNode>();
            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            object? last = null;
            for (dynamic node = endpoint; node is not null; node = node.GetParent())
            {
                object current = node;
                last = current;
                if (!visited.Add(current)) throw new InvalidDataException("SWISS_TREE_READBACK_FAILED");
                if (known.TryGetValue(current, out var cached))
                {
                    path.Add(cached);
                    continue;
                }
                string guid = node.GUID;
                if (!Guid.TryParse(guid, out var key) || key == Guid.Empty || !identities.Add(key))
                    throw new InvalidDataException("SWISS_TREE_READBACK_FAILED");
                int? number = holderNumber.HasValue && ReferenceEquals(current, endpoint) ? (int)node.N : null;
                string role = number.HasValue ? "ToolHolder" : machine.GetNodeTypeByNode(node).ToString();
                if (role == "Unknown") role = machine.GetSTMAxisIdByAdditNode(node);
                if (string.IsNullOrEmpty(role) || (number.HasValue && number != holderNumber))
                    throw new InvalidDataException("SWISS_TREE_READBACK_FAILED");
                string? address = node.AxisParameters?.Address;
                string connection = node.GetIncomingConnectionType().ToString();
                SwissJoint? joint = connection is "Linear" or "Rotary" ? ReadJoint(node, connection == "Rotary") : null;
                var entry = new SwissChainNode(guid, role, string.IsNullOrEmpty(address) ? null : address,
                    connection, number, joint);
                known.Add(current, entry);
                path.Add(entry);
            }
            path.Reverse();
            if (!ReferenceEquals(last, root))
                throw new InvalidDataException("SWISS_TREE_READBACK_FAILED");
            return path.ToArray();
        }

        return new(Trace(turn, 7), Trace(axial, 11),
            Trace((object)machine.MainSpindle), Trace((object)machine.SubSpindle),
            y2 is null ? null : Trace(y2));
    }
}
