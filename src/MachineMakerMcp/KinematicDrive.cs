using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed record KinematicDrive(string Source, double Ratio, double Offset)
{
    internal string RootId { get; init; } = "";
    internal double RootRatio { get; init; }
    internal double RootOffset { get; init; }
    internal double RootHome { get; init; }
    internal double RootDesign { get; init; }

    internal double Position(double command) => Math.FusedMultiplyAdd(RootRatio, command, RootOffset);

    internal static KinematicDrive? Parse(JsonElement input, Dictionary<string, JsonElement> node, string context)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return null;
        string path = context + ".drive";
        var fields = KinematicTree.Fields(input, path, "source", "ratio", "offset");
        foreach (var key in new[] { "address", "parameterId", "home", "design", "channel", "scale", "control",
                     "increment", "hasBrake", "stations", "priority", "order", "rapidFeed", "supportShortestPathRotation" })
            if (node[key].ValueKind != JsonValueKind.Undefined)
                throw Error(path, "omit " + key + " on a driven axis");

        var source = KinematicTree.ReadText(fields["source"], path + ".source");
        var ratio = KinematicSettings.Number(fields["ratio"], path + ".ratio");
        if ((float)ratio == 0) throw Error(path, "expected a nonzero ratio within the MachineCore range");
        var offset = fields["offset"].ValueKind == JsonValueKind.Undefined ? 0
            : KinematicSettings.Number(fields["offset"], path + ".offset");
        return new(source, ratio, offset);
    }

    internal static KinematicNode[] Resolve(KinematicNode[] ordered, Dictionary<string, KinematicNode> authored)
    {
        var resolved = ordered.Where(n => n.Drive == null).ToDictionary(n => n.Id);
        foreach (var node in ordered)
        {
            var pending = new Stack<KinematicNode>();
            var seen = new HashSet<string>();
            var current = node;
            while (!resolved.ContainsKey(current.Id))
            {
                if (!seen.Add(current.Id))
                    throw Error(current.Id, "cycle in axis drives");
                pending.Push(current);
                var sourceId = current.Drive!.Source;
                if (!authored.TryGetValue(sourceId, out var source) || source.Id != sourceId || source.Kind != current.Kind)
                    throw Error(current.Id, "source must be an axis node ID of the same kind");
                current = source;
            }
            while (pending.TryPop(out var follower))
            {
                var drive = follower.Drive!;
                var source = resolved[drive.Source];
                var upstream = source.Drive;
                var root = upstream == null ? source : resolved[upstream.RootId];
                if (root.Control == "Indexed" || root.ShortestPath == true)
                    throw Error(follower.Id, "source axis must support continuous coordinates without shortest-path wrapping");

                drive = drive with
                {
                    RootId = root.Id,
                    RootRatio = drive.Ratio * (upstream?.RootRatio ?? 1),
                    RootOffset = Math.FusedMultiplyAdd(drive.Ratio, upstream?.RootOffset ?? 0, drive.Offset),
                    RootHome = root.Home,
                    RootDesign = root.Design
                };
                if (!float.IsFinite((float)drive.RootRatio) || (float)drive.RootRatio == 0 ||
                    !double.IsFinite(drive.RootOffset))
                    throw Error(follower.Id, "composed drive exceeds the MachineCore range");

                double start = drive.Position(root.Min), end = drive.Position(root.Max);
                double home = drive.Position(root.Home), design = drive.Position(root.Design);
                if (!float.IsFinite((float)design) || !float.IsFinite((float)home) ||
                    (!follower.Unlimited && (root.Unlimited || Math.Min(start, end) < follower.Min ||
                                              Math.Max(start, end) > follower.Max)))
                    throw Error(follower.Id, "the source travel or reference positions exceed the driven axis range");

                resolved.Add(follower.Id, follower with
                {
                    Drive = drive, ParameterId = root.ParameterId, Channel = root.Channel,
                    Control = root.Control, Design = design, Home = home
                });
            }
        }
        return ordered.Select(n => resolved[n.Id]).ToArray();
    }

    private static McpException Error(string path, string message) => new($"KINEMATIC_DRIVE: {path}: {message}");
}
