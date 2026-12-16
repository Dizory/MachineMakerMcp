using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class ArchiveGraph
{
    private static bool IsSpecializedRobot(Unit owner) => owner is ArchivedHeavyDuty or ArchivedPalletizing;

    internal static bool IsSpecializedRobot(KinematicTree tree) =>
        tree.Group == "Robot" && tree.Nodes.Any(node => node.Drive == null && node.Address == "Aux" + node.Id &&
            node.Id is ("Joint2_1" or "Joint2_2" or "HorizontalLock_J3" or "HorizontalLockYoke_J2"));

    internal static bool IsPalletizingExtraAxis(string id) =>
        Regex.IsMatch(id, @"\AExtraAxis[1-9][0-9]*(?:Comp(?:Joint[1-4]|Yoke|Lock|E[1-9][0-9]*))?(?:Inverted)?\z", RegexOptions.CultureInvariant);

    internal static bool IsPalletizingMainJoint(string? id) => id is "Joint1" or "Joint2" or "Joint3" or "Joint4";

    internal static string? ExplicitPalletizingCompensation(string id, IReadOnlyDictionary<string, KinematicNode> nodes)
    {
        var match = Regex.Match(id, @"Comp(Joint[1-4]|Yoke|Lock|E[1-9][0-9]*)(?:Inverted)?\z", RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        string source = match.Groups[1].Value;
        if (source == "Yoke") return "HorizontalLockYoke_J2";
        if (source == "Lock") return "HorizontalLock_J3";
        if (IsPalletizingMainJoint(source)) return source;
        string prefix = "ExtraAxis" + source[1..];
        var candidates = nodes.Keys.Where(key => IsPalletizingExtraAxis(key) &&
            (key == prefix || key.StartsWith(prefix + "Comp", StringComparison.Ordinal) || key == prefix + "Inverted")).ToArray();
        if (candidates.Length != 1)
            throw new McpException("MMM_SPECIALIZED_ROBOT_STRUCTURE: unresolved compensation source for " + id);
        return candidates[0];
    }

    internal static string? PalletizingCompensation(KinematicNode extra, IReadOnlyDictionary<string, KinematicNode> nodes)
    {
        if (ExplicitPalletizingCompensation(extra.Id, nodes) is { } explicitSource) return explicitSource;
        string? ancestor = extra.Parent;
        while (ancestor != null && IsPalletizingExtraAxis(ancestor))
            ancestor = nodes[ancestor].Parent;
        return IsPalletizingMainJoint(ancestor) ? ancestor : null;
    }

    private static Robot? SpecializedRobot(KinematicNode[] parts)
    {
        bool heavy = parts.Any(p => p.Address == "Aux" + p.Id && p.Id is "Joint2_1" or "Joint2_2");
        bool pallet = parts.Any(p => p.Address == "Aux" + p.Id && p.Id is "HorizontalLock_J3" or "HorizontalLockYoke_J2");
        if (!heavy && !pallet) return null;
        var nodes = parts.ToDictionary(n => n.Id, StringComparer.Ordinal);
        bool flexible = heavy && nodes.GetValueOrDefault("Joint2_2")?.Parent == "Joint1";
        int count = pallet ? 4 : 6;
        void Require(string id, string kind, string? parent)
        {
            if (!nodes.TryGetValue(id, out var node) || node.Kind != kind || node.Parent != parent ||
                id is "Joint2_1" or "Joint2_2" or "HorizontalLock_J3" or "HorizontalLockYoke_J2" && node.Address != "Aux" + id ||
                node.Drive != null || (kind == "rotary" && node.Address == null))
                throw new McpException("MMM_SPECIALIZED_ROBOT_STRUCTURE: " + id);
        }

        var extras = pallet ? parts.Where(part => IsPalletizingExtraAxis(part.Id)).ToArray() : [];
        if (heavy && pallet || extras.Length > 32 || parts.Length != count + 5 + extras.Length)
            throw new McpException("MMM_SPECIALIZED_ROBOT_STRUCTURE: use archiveArguments from generate_specialized_robot_layout.");
        Require("Base", "base", null);
        Require("RobotBase", "fixed", "Base");
        for (int i = 1; i <= count; i++)
            Require("Joint" + i, "rotary", i switch
            {
                1 => "RobotBase",
                3 when flexible => "Joint2_1",
                4 when pallet => "HorizontalLock_J3",
                _ => "Joint" + (i - 1)
            });
        Require("Flange", "fixed", "Joint" + count);
        if (pallet)
        {
            Require("HorizontalLockYoke_J2", "rotary", "Joint2");
            Require("HorizontalLock_J3", "rotary", "Joint3");
            var preceding = new HashSet<string>(StringComparer.Ordinal);
            foreach (var extra in extras)
            {
                Require(extra.Id, "rotary", extra.Parent);
                string? parent = extra.Parent;
                if (parent == null || !nodes.ContainsKey(parent) ||
                    parent is not ("RobotBase" or "Joint1" or "Joint2" or "Joint3" or "Joint4" or
                        "HorizontalLockYoke_J2" or "HorizontalLock_J3") && !IsPalletizingExtraAxis(parent))
                    throw new McpException("MMM_SPECIALIZED_ROBOT_STRUCTURE: " + extra.Id);
                string? compensation = PalletizingCompensation(extra, nodes);
                if (compensation != null && IsPalletizingExtraAxis(compensation) && !preceding.Contains(compensation) ||
                    (compensation != null) != (extra.Address == "Aux" + extra.Id) ||
                    compensation == null && extra.Id.EndsWith("Inverted", StringComparison.Ordinal) ||
                    compensation == parent && IsPalletizingMainJoint(parent) &&
                    extra.Direction.Zip(nodes[parent].Direction, (a, b) => a * b).Sum() < 1 - 1e-10)
                    throw new McpException("MMM_SPECIALIZED_ROBOT_STRUCTURE: " + extra.Id);
                preceding.Add(extra.Id);
            }
            return new ArchivedPalletizing();
        }
        Require("Joint2_1", "rotary", "Joint2");
        Require("Joint2_2", "rotary", flexible ? "Joint1" : "Joint2_1");
        return flexible ? new ArchivedFlexibleHeavyDuty() : new ArchivedHeavyDuty();
    }

    private static void CompleteSpecializedRobot(Unit owner, KinematicTree tree, Dictionary<string, Part> nodes,
        Dictionary<string, byte[]> assets, bool generateCh, ref long remaining, CancellationToken token)
    {
        bool pallet = owner is ArchivedPalletizing;
        int count = pallet ? 4 : 6;
        string first = pallet ? "HorizontalLock_J3" : "Joint2_1";
        string second = pallet ? "HorizontalLockYoke_J2" : "Joint2_2";
        var firstPart = nodes[first];
        var secondPart = nodes[second];
        foreach (var auxiliary in new[] { firstPart, secondPart })
        {
            auxiliary.AxisParameters = null;
            if (!pallet) ((Movement)auxiliary.ConnectionPlaces[0].Connection!).HasEngine = false;
        }
        if (!pallet)
        {
            bool flexible = owner is ArchivedFlexibleHeavyDuty;
            ((Movement)firstPart.ConnectionPlaces[0].Connection!).IsInverted = !flexible;
            ((Movement)secondPart.ConnectionPlaces[0].Connection!).IsInverted = flexible;
        }

        // Native classes look up the primary joints and auxiliary links by
        // index, independent of how the parent-first construction ordered them.
        var root = nodes["Base"];
        var mounting = nodes["RobotBase"];
        var mountingLink = mounting.ConnectionPlaces[0].Connection!;
        root.ConnectionPlaces.Remove(mountingLink.Parent);
        var firstJoint = nodes["Joint1"];
        var firstJointSocket = firstJoint.ConnectionPlaces[0].Connection!.Parent;
        firstJointSocket.Owner = root;
        root.ConnectionPlaces.Add(firstJointSocket);
        firstJoint.Location = new(KinematicPoses.Multiply(mounting.Location.Values, firstJoint.Location.Values));
        foreach (var holder in mounting.ConnectionPlaces.Where(place => place.Connection == null))
        {
            holder.Owner = root;
            holder.Location = new(KinematicPoses.Multiply(mounting.Location.Values, holder.Location.Values));
            root.ConnectionPlaces.Add(holder);
        }
        if (mounting.VisualModel.FileName.Length != 0)
            MergeRobotImages(root, [(mounting.VisualModel, mounting.Location.Values)], assets, generateCh, ref remaining, token);

        owner.Nodes.Clear();
        owner.Nodes.Add(nodes["Base"]);
        for (int i = 1; i <= count; i++) owner.Nodes.Add(nodes["Joint" + i]);
        owner.Nodes.Add(firstPart);
        owner.Nodes.Add(secondPart);
        if (owner is ArchivedPalletizing palletizing)
        {
            palletizing.HorizontalLock_J3 = firstPart;
            palletizing.HorizontalLockYoke_J2 = secondPart;
            var sourceNodes = tree.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
            foreach (var extra in tree.Nodes.Where(node => IsPalletizingExtraAxis(node.Id)))
            {
                var part = nodes[extra.Id];
                var parent = extra.Parent == "RobotBase" ? root : nodes[extra.Parent!];
                if (parent == root)
                {
                    var socket = part.ConnectionPlaces[0].Connection!.Parent;
                    socket.Owner = root;
                    root.ConnectionPlaces.Add(socket);
                    part.Location = new(KinematicPoses.Multiply(mounting.Location.Values, part.Location.Values));
                }
                if (PalletizingCompensation(extra, sourceNodes) != null) part.AxisParameters = null;
                if (part.AxisParameters != null) part.AxisParameters.Id = owner.Nodes.Count;
                owner.Nodes.Add(part);
                palletizing.ExtraAxes.Add(new()
                {
                    Node = part,
                    AttachedToNode = parent,
                    InvertDirection = extra.Id.EndsWith("Inverted", StringComparison.Ordinal),
                    CompensationNode = ExplicitPalletizingCompensation(extra.Id, sourceNodes) is { } source ? nodes[source] :
                        PalletizingCompensation(extra, sourceNodes) == extra.Parent ? parent : null
                });
            }
        }
        for (int i = 1; i <= count; i++)
            owner.Nodes[i].AxisParameters!.Id = i;

        string endId = "Joint" + count;
        var end = nodes[endId];
        var flange = nodes["Flange"];
        var incoming = flange.ConnectionPlaces[0].Connection!;
        end.ConnectionPlaces.Remove(incoming.Parent);
        var endToFlange = KinematicPoses.Multiply(
            KinematicXml.InverseBasis(tree.Nodes.Single(node => node.Id == endId)), flange.Location.Values);
        end.ConnectionPlaces.Insert(1, new(end, "Flange") { Location = new(endToFlange) });
        foreach (var holder in flange.ConnectionPlaces.Where(place => place.Connection == null))
        {
            holder.Owner = end;
            holder.Location = new(KinematicPoses.Multiply(endToFlange, holder.Location.Values));
            end.ConnectionPlaces.Add(holder);
        }
        if (flange.VisualModel.FileName.Length != 0)
            MergeRobotImages(end, [(flange.VisualModel, endToFlange)], assets, generateCh, ref remaining, token);
    }

    [DataContract(Name = "Robot6AxesHeavyDuty", Namespace = Mechanisms, IsReference = true)]
    private class ArchivedHeavyDuty : Arm;

    [DataContract(Name = "Robot6AxesFlexibleHeavyDuty", Namespace = Mechanisms, IsReference = true)]
    private sealed class ArchivedFlexibleHeavyDuty : ArchivedHeavyDuty;

    [DataContract(Name = "Robot4Axes", Namespace = Mechanisms, IsReference = true)]
    private abstract class ArchivedRobot4 : Robot;

    [DataContract(Name = "Palletizing", Namespace = Mechanisms, IsReference = true)]
    private sealed class ArchivedPalletizing : ArchivedRobot4
    {
        [DataMember] public Part HorizontalLock_J3 = null!;
        [DataMember] public Part HorizontalLockYoke_J2 = null!;
        [DataMember] public List<ArchivedPalletizingExtraAxis> ExtraAxes = [];
    }

    [DataContract(Name = "PalletizingExtraAxis", Namespace = Mechanisms, IsReference = true)]
    private sealed class ArchivedPalletizingExtraAxis
    {
        [DataMember] public Part Node = null!;
        [DataMember] public Part AttachedToNode = null!;
        [DataMember] public bool InvertDirection;
        [DataMember] public Part? CompensationNode;
    }
}
