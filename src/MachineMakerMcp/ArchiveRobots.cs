using System.Runtime.Serialization;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class ArchiveGraph
{
    private static Unit NewRobot(KinematicTree tree, KinematicNode[] parts)
    {
        if (parts.Length == 1) return new Body();
        if (parts[0].Parent != null || parts[0].Kind != "base" ||
            parts.Skip(1).Where((part, i) => !string.Equals(part.Parent, parts[i].Id, StringComparison.OrdinalIgnoreCase) ||
                part.Kind is not ("fixed" or "rotary" or "linear")).Any())
            throw new McpException("MMM_ROBOT_CHAIN: expected one serial chain of fixed and moving nodes.");
        if (parts.Skip(1).Any(part => part.Kind == "fixed" && part.Image != null))
            throw new McpException("MMM_ROBOT_FIXED_IMAGE: use the XML scheme to retain visual models on fixed spacer nodes.");

        string topology = string.Concat(parts.Where(p => p.IsMotion).Select(p => p.Kind == "rotary" ? 'R' : 'P'));
        Robot robot = topology switch
        {
            "RRRRRR" => new Arm(),
            "RRRRRRR" => new ArchivedCobot7(),
            "RRPR" => new ArchivedScara4(),
            "PRRR" => new ArchivedScara4 { CurrentKinematicType = ScaraMotion.ColumnType },
            _ => throw new McpException("MMM_ROBOT_CHAIN: expected 6R, 7R, RRPR or PRRR; for other mechanisms use an XML scheme or import .mmm.")
        };
        robot.Name = tree.Name;
        robot.Brand = "Generic";
        return robot;
    }

    private static void CompleteRobot(Unit owner, KinematicTree tree, Dictionary<string, Part> nodes)
    {
        if (owner is not Robot) return;

        var chain = tree.Nodes.Where(n => nodes.ContainsKey(n.Id)).ToArray();
        Part mounting = nodes[chain[0].Id];
        double[] spacer = Identity();
        double[] mountingInverse = Identity();
        foreach (var node in chain.Skip(1))
        {
            var part = nodes[node.Id];
            if (node.Kind == "fixed")
            {
                spacer = KinematicPoses.Multiply(spacer, part.Location.Values);
                var fixedLink = part.ConnectionPlaces[0].Connection!;
                fixedLink.Parent.Owner.ConnectionPlaces.Remove(fixedLink.Parent);
                // Move authored holder sockets with their complete frame. The fixed
                // node's incoming and outgoing sockets belong to the joint graph.
                foreach (var holder in part.ConnectionPlaces.Where(place => place.Connection == null))
                {
                    holder.Owner = mounting;
                    holder.Location = new(KinematicPoses.Multiply(mountingInverse,
                        KinematicPoses.Multiply(spacer, holder.Location.Values)));
                    mounting.ConnectionPlaces.Add(holder);
                }
                owner.Nodes.Remove(part);
                continue;
            }

            var incoming = part.ConnectionPlaces[0].Connection!;
            if (incoming.Parent.Owner != mounting)
            {
                incoming.Parent.Owner.ConnectionPlaces.Remove(incoming.Parent);
                incoming.Parent.Owner = mounting;
                incoming.Parent.Location = new(mountingInverse);
                mounting.ConnectionPlaces.Add(incoming.Parent);
                part.Location = new(KinematicPoses.Multiply(spacer, part.Location.Values));
            }
            mounting = part;
            mountingInverse = KinematicXml.InverseBasis(node);
            spacer = Identity();
        }
        // MM19 finds its end-effector socket by index on the last moving link.
        mounting.ConnectionPlaces.Insert(1, new(mounting, "Flange") { Location = new(KinematicPoses.Multiply(mountingInverse, spacer)) });
    }

    private static Type[] AdditionalRobotTypes() => [typeof(ArchivedCobot7), typeof(ArchivedScara4)];

    [DataContract(Name = "Cobot", Namespace = Mechanisms, IsReference = true)]
    private abstract class ArchivedCobot : Robot;

    [DataContract(Name = "Cobot7Axes", Namespace = Mechanisms, IsReference = true)]
    private sealed class ArchivedCobot7 : ArchivedCobot;

    [DataContract(Name = "Scara", Namespace = Mechanisms, IsReference = true)]
    private abstract class ArchivedScara : Robot;

    [DataContract(Name = "KinematicType", Namespace = Mechanisms)]
    private enum ScaraMotion
    {
        [EnumMember] Standard,
        [EnumMember] ColumnType
    }

    [DataContract(Name = "Scara4Axes", Namespace = Mechanisms, IsReference = true)]
    private sealed class ArchivedScara4 : ArchivedScara
    {
        [DataMember] public ScaraMotion CurrentKinematicType;
        [DataMember] public Part Joint1 { get => Nodes[1]; set => throw new NotSupportedException(); }
        [DataMember] public Part Joint2 { get => Nodes[2]; set => throw new NotSupportedException(); }
        [DataMember] public Part Joint3 { get => Nodes[3]; set => throw new NotSupportedException(); }
        [DataMember] public Part Joint4 { get => Nodes[4]; set => throw new NotSupportedException(); }
        [DataMember] public Joint ConnectionA1 { get => Joint1.ConnectionPlaces[0].Connection!; set => throw new NotSupportedException(); }
        [DataMember] public Joint ConnectionA2 { get => Joint2.ConnectionPlaces[0].Connection!; set => throw new NotSupportedException(); }
        [DataMember] public Joint ConnectionA3 { get => Joint3.ConnectionPlaces[0].Connection!; set => throw new NotSupportedException(); }
        [DataMember] public Joint ConnectionA4 { get => Joint4.ConnectionPlaces[0].Connection!; set => throw new NotSupportedException(); }
    }
}
