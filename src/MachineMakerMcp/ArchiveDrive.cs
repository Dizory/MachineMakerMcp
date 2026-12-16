using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class ArchiveGraph
{
    // Keep the command separate from the physical slide. In MM19 only a rotary
    // donor dispatches the same raw position to both kinds of joint. Neither
    // the synthetic parent-free motion nor its angular units belong in SC XML.
    private static KinematicTree AddRotaryDrivers(KinematicTree tree, ArchiveSource recipe)
    {
        var targets = tree.Nodes.Where(n => n.Kind == "rotary" && n.Drive != null)
            .Select(n => n.Drive!.RootId).ToHashSet(StringComparer.Ordinal);
        var masters = tree.Nodes.Where(n => n.Kind == "linear" && n.Drive == null && targets.Contains(n.Id)).ToArray();
        if (masters.Length == 0) throw new McpException("MMM_ROTARY_DRIVER: no linear command with rotary followers");
        var ids = tree.Nodes.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var donors = new Dictionary<string, KinematicNode>(StringComparer.Ordinal);
        int serial = 0;
        foreach (var slide in masters)
        {
            string id;
            do { id = "McpRotaryDriver" + (++serial).ToString(System.Globalization.CultureInfo.InvariantCulture); }
            while (!ids.Add(id));
            donors.Add(slide.Id, new KinematicNode(id, tree.Nodes[0].Id, "rotary", [0,0,0], [0,0,1],
                slide.Address, slide.Min, slide.Max, slide.Home, slide.Design, slide.Control, slide.Channel, 0, null)
            {
                Unlimited = slide.Unlimited, Increment = slide.Increment, HasBrake = slide.HasBrake, ClampId = slide.ClampId
            });
        }
        recipe.RotaryDrivers = masters.Select(m => new ArchiveSource.Driver(m.Address!, m.Id, donors[m.Id].Id)).ToArray();
        var nodes = tree.Nodes.Select(n =>
        {
            if (n.Drive is { } drive && donors.TryGetValue(drive.RootId, out var donor))
                return n with { Drive = drive with { RootId = donor.Id } };
            if (!donors.TryGetValue(n.Id, out var master)) return n;
            return n with
            {
                Address = null,
                Drive = new KinematicDrive(master.Id, n.Scale, 0)
                {
                    RootId = master.Id, RootRatio = n.Scale, RootDesign = n.Design, RootHome = n.Home
                }
            };
        });
        return tree with { Nodes = [..nodes, ..donors.Values] };
    }

    // MachineCore dispatches motions by the kind of the master connection. The
    // linear dispatcher ignores rotary followers, even when Scale is supplied.
    private static Dictionary<string, KinematicNode> LinkedArchiveDrives(KinematicTree tree)
    {
        var byId = tree.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var links = new Dictionary<string, KinematicNode>(StringComparer.Ordinal);
        foreach (var node in tree.Nodes)
        {
            if (node.Drive is not { } drive) continue;
            var master = byId[drive.RootId];
            if (drive.Nonlinear || !double.IsFinite(drive.RootRatio) || master.Drive != null ||
                master.Address == null || master.Kind == "linear" && node.Kind != "linear")
                throw new McpException("MMM_LINKED_MOTION: " + node.Id +
                    ". For a linear command with rotary followers use rotaryDriver=true (angular editor input) or archivePose.");
            links.Add(node.Id, master);
        }
        return links;
    }

    private static void ApplyLinkedArchiveDrives(Unit owner, Dictionary<string, Part> nodes,
        Dictionary<string, KinematicNode> links, KinematicTree tree)
    {
        foreach (var node in tree.Nodes)
        {
            if (!links.TryGetValue(node.Id, out var master)) continue;
            Part donor = nodes[master.Id], follower = nodes[node.Id];
            // Keep the follower's image and sockets. Only the motion command is shared.
            follower.AxisParameters = new(master, donor.AxisParameters!.Id) { Scale = node.XmlScale };
            if (!owner.m_ClonedNodes.TryGetValue(donor, out var followers))
                owner.m_ClonedNodes.Add(donor, followers = []);
            followers.Add(follower);
            owner.Nodes.Remove(follower);
        }
    }

    private static Dictionary<string, KinematicNode> NativeArchiveDrives(KinematicTree tree)
    {
        var result = new Dictionary<string, KinematicNode>(StringComparer.Ordinal);
        var byId = tree.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var parents = tree.Nodes.Select(n => n.Parent).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var follower in tree.Nodes.Where(n => n.Drive != null))
        {
            var drive = follower.Drive!;
            var source = byId[drive.Source];
            // The editor copies joint data and forwards the donor's position to each clone.
            if (tree.NativeSwiss || tree.Group is not ("Milling" or "Turning" or "MillTurn" or "WireEDM") ||
                drive.Nonlinear || drive.Ratio != 1 || drive.Offset != 0 || source.Drive != null || source.Scale != 1 ||
                source.Kind != follower.Kind || source.Parent != follower.Parent ||
                source.Unlimited != follower.Unlimited || source.Min != follower.Min || source.Max != follower.Max ||
                !source.Direction.SequenceEqual(follower.Direction) ||
                source.Kind == "rotary" && !source.Direction.SequenceEqual(new double[] { 0, 0, 1 }) ||
                source.Rotation.Any(x => x != 0) || follower.Rotation.Any(x => x != 0) ||
                parents.Contains(source.Id) || parents.Contains(follower.Id) ||
                !SameArchiveDriveImage(source.Image, follower.Image))
                throw ArchiveDriveError(follower.Id);
            result.Add(follower.Id, source);
        }
        return result;
    }

    private static bool SameArchiveDriveImage(KinematicImage? source, KinematicImage? follower) =>
        source == null && follower == null ||
        source is { Frame: "local" } && follower is { Frame: "local" } &&
        source.Sha256 == follower.Sha256 && source.AllowEmptyAxis == follower.AllowEmptyAxis;

    private static void ApplyNativeArchiveDrives(Unit owner, Dictionary<string, Part> nodes,
        Dictionary<string, KinematicNode> drives)
    {
        foreach (var (followerId, source) in drives)
        {
            Part donor = nodes[source.Id], clone = nodes[followerId];
            clone.AxisParameters = new(source, donor.AxisParameters!.Id);
            var image = donor.VisualModel;
            clone.VisualModel = new Image
            {
                Location = new(image.Location.Values), FileName = image.FileName, CHFileName = image.CHFileName,
                SkinColor = image.SkinColor, m_Visibility = image.m_Visibility,
                m_Transparence = image.m_Transparence, ClickThrough = image.ClickThrough
            };
            if (!owner.m_ClonedNodes.TryGetValue(donor, out var followers))
                owner.m_ClonedNodes.Add(donor, followers = []);
            followers.Add(clone);
            owner.Nodes.Remove(clone);
        }
    }

    internal static Dictionary<XElement, XElement> ReadNativeArchiveDrives(XElement root, XElement[] nodes,
        Func<XElement, XElement> resolve)
    {
        var result = new Dictionary<XElement, XElement>();
        var donors = new HashSet<XElement>();
        var graphNodes = nodes.ToHashSet();
        foreach (var entry in ArchiveDriveChild(root, "m_ClonedNodes")?.Elements() ?? [])
        {
            if (ArchiveDriveChild(entry, "Key") is not { } key || ArchiveDriveChild(entry, "Value") is not { } value ||
                !value.HasElements || entry.Elements().Count() != 2)
                throw ArchiveDriveError("clone registry");
            XElement source = resolve(key);
            if (!graphNodes.Contains(source) || source == nodes[0] || !donors.Add(source))
                throw ArchiveDriveError("clone donor");
            foreach (var followerReference in value.Elements())
            {
                if (graphNodes.Count + result.Count >= 512) throw ArchiveDriveError("clone limit");
                XElement follower = resolve(followerReference);
                if (graphNodes.Contains(follower) || !result.TryAdd(follower, source))
                    throw ArchiveDriveError("clone follower");
                if (ArchiveDriveChild(source, "VisualModel") is not { } sourceImage ||
                    ArchiveDriveChild(follower, "VisualModel") is not { } followerImage)
                    throw ArchiveDriveError("clone visual model");
                var from = resolve(sourceImage);
                var to = resolve(followerImage);
                foreach (string field in new[] { "FileName", "CHFileName", "ClickThrough", "m_Visibility", "m_Transparence" })
                    if (ArchiveDriveChild(from, field)?.Value != ArchiveDriveChild(to, field)?.Value)
                        throw ArchiveDriveError("clone visual file");
                foreach (string field in new[] { "Location", "SkinColor" })
                {
                    if (ArchiveDriveChild(from, field) is not { } left || ArchiveDriveChild(to, field) is not { } right)
                        throw ArchiveDriveError("clone visual frame");
                    if (!SameWireElement(resolve(left), resolve(right))) throw ArchiveDriveError("clone visual frame");
                }
            }
        }
        return result;
    }

    internal static void RestoreNativeArchiveDrives(JsonArray nodes, Dictionary<XElement, string> keys,
        Dictionary<XElement, XElement> drives)
    {
        if (drives.Count == 0) return;
        var byId = nodes.OfType<JsonObject>().ToDictionary(n => n["id"]!.GetValue<string>(), StringComparer.Ordinal);
        var parents = byId.Values.Select(n => (string?)n["parent"]).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var (clone, donor) in drives)
        {
            string followerId = keys[clone], sourceId = keys[donor];
            var follower = byId[followerId];
            var source = byId[sourceId];
            if (parents.Contains(followerId) || parents.Contains(sourceId) ||
                (string?)source["kind"] is not ("linear" or "rotary") || (double?)source["scale"] != 1)
                throw ArchiveDriveError(followerId);
            foreach (string property in new[] { "parent", "kind", "direction", "address", "scale", "channel", "control",
                "hasBrake", "increment", "unlimited", "min", "max", "home", "design", "supportShortestPathRotation" })
                if (!JsonNode.DeepEquals(source[property], follower[property]))
                    throw ArchiveDriveError(followerId);
            foreach (string property in new[] { "address", "scale", "channel", "control", "hasBrake",
                "increment", "home", "design", "supportShortestPathRotation" })
                follower.Remove(property);
            follower["drive"] = new JsonObject { ["source"] = sourceId, ["ratio"] = 1 };
        }
    }

    private static bool SameWireElement(XElement left, XElement right)
    {
        var a = new XElement(left);
        var b = new XElement(right);
        XNamespace references = "http://schemas.microsoft.com/2003/10/Serialization/";
        a.DescendantsAndSelf().Attributes(references + "Id").Remove();
        b.DescendantsAndSelf().Attributes(references + "Id").Remove();
        return XNode.DeepEquals(a, b);
    }

    private static XElement? ArchiveDriveChild(XElement element, string key)
    {
        return element.Elements().Where(e => e.Name.LocalName == key).Take(2).ToArray() switch
        {
            [] => null,
            [var value] => value,
            _ => throw ArchiveDriveError("duplicate " + key)
        };
    }

    private static McpException ArchiveDriveError(string detail) =>
        new("MMM_DRIVE_REQUIRES_SCHEME: " + detail +
            ". Native archive motion supports identical leaf-axis clones; use create_kinematic_draft for other drives.");
}
