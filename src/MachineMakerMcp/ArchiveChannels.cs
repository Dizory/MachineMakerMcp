using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed partial class AssemblyArchive
{
    private static readonly XNamespace SubMachineNs = ArchiveGraph.Model + ".Submachine";
    private static readonly XNamespace ContractArrays = ArchiveGraph.Prefix + "System.Collections.Generic";
    private static readonly XNamespace PrimitiveArrays = "http://schemas.microsoft.com/2003/10/Serialization/Arrays";
    private static readonly string[] ChannelLinks =
        ["ToolNode", "WrkNode", "XAxisID", "YAxisID", "ZAxisID", "ToolAxisID", "OriginG54BaseNode"];

    private static string[] ApplyArchiveChannels(XElement root, JsonElement definition, string[] schemeOnly,
        bool includeScheme)
    {
        bool hasChannels = definition.TryGetProperty("submachines", out var channels);
        bool hasCollisions = definition.TryGetProperty("collisionPairs", out var collisions);
        if (!hasChannels && !hasCollisions) return schemeOnly;

        var index = Objects(root);
        var owner = Resolve(root.Element(AssemblyNs + "Mechanisms")!.Elements().First(), index);
        var objects = ArchiveChannelObjects(owner, index).ToArray();
        var targets = objects.ToLookup(entry => entry.Name, StringComparer.Ordinal);
        var parts = objects.Where(entry => !entry.IsConnector).ToArray();
        var mechanismGuid = RequiredGuid(Child(owner, "GUID"));
        var remaining = schemeOnly.Where(path => path is not ("submachines" or "collisionPairs")).ToList();
        bool swiss = TypeName(owner) == "SwissType2FBMachine";
        Dictionary<string, XElement> swissAxes = new(StringComparer.Ordinal);

        if (swiss)
        {
            foreach (string role in new[] { "X1", "Y1", "Z1", "C1", "X2", "Y2", "Z2", "C2", "B" })
                if (Child(owner, role) is { } axis)
                    swissAxes.Add("Axis" + role, Resolve(axis, index));
        }

        string? Find(string id, bool allowConnector) => FindObject(id, allowConnector)?.Guid;

        ArchiveChannelObject? FindObject(string id, bool allowConnector)
        {
            if (swissAxes.TryGetValue(id, out var physicalAxis))
                return parts.SingleOrDefault(entry => entry.Element == physicalAxis);
            var results = targets[id].Where(entry => allowConnector || !entry.IsConnector).Take(2).ToArray();
            return results is [var match] ? match : null;
        }

        if (hasChannels)
        {
            if (channels.ValueKind != JsonValueKind.Array || channels.GetArrayLength() > 512)
                throw new McpException("MMM_SUBMACHINES_FORMAT");
            var list = root.Element(AssemblyNs + "SubMachines")!;
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var addresses = parts.Select(entry => Child(ArchiveAxis(entry.Element, index), "Address")?.Value)
                .OfType<string>().ToHashSet(StringComparer.Ordinal);
            Dictionary<string, string> kinds = new(StringComparer.Ordinal);
            if (definition.TryGetProperty("nodes", out var authored))
                foreach (var node in authored.EnumerateArray())
                    kinds.Add(node.GetProperty("id").GetString()!, node.GetProperty("kind").GetString()!);
            var setups = channels.EnumerateArray().Select((setup, ordinal) =>
                KinematicSubmachines.Build(setup, $"submachines[{ordinal}]", ids, addresses, ResolveNode)).ToArray();
            // MM19 cannot discriminate a projected 5x / Trevisan row from a
            // native SubMachine for the same channel and pair of holders.
            // Prefer a real, authored row independent of the order in the XML.
            static (string?, string?, string?) ConnectionKey(XElement item) =>
                ((string?)item.Element("Channel")?.Attribute("DefaultValue"),
                 (string?)item.Element("ToolNode")?.Attribute("DefaultValue"),
                 (string?)item.Element("WrkNode")?.Attribute("DefaultValue"));
            var authoredRows = setups.Where(s => (string?)s.Attribute("Type") == "SubMachine")
                .Select(ConnectionKey).ToHashSet();
            int i = 0;
            foreach (var validated in setups)
            {
                string path = $"submachines[{i++}]";
                string type = (string)validated.Attribute("Type")!;
                if (type != "SubMachine")
                {
                    if (!includeScheme || authoredRows.Contains(ConnectionKey(validated)))
                    {
                        remaining.Add(path);
                        continue;
                    }
                    // Ordinary project rows can carry the common members. Only the scheme
                    // supports the specialized type and its extra axis assignments.
                    remaining.Add(path + ".type");
                    if (type == "SubMachine5x")
                    {
                        remaining.Add(path + ".r1Axis");
                        remaining.Add(path + ".r2Axis");
                    }
                    else
                    {
                        remaining.Add(path + ".uAxis");
                    }
                }

                string Id(string key) => (string?)validated.Element(key)?.Attribute("DefaultValue") ?? "";
                string Link(string key, bool allowConnector = false)
                {
                    string id = Id(key);
                    return id.Length == 0 ? "" : Find(id, allowConnector) ??
                        throw new McpException($"MMA_CHANNEL_TARGET: {path}.{key}: {id}");
                }

                var origin = validated.Element("OriginG54")?.Element("Translation");
                double Offset(string key) => (double?)origin?.Element(key)?.Attribute("DefaultValue") ?? 0;
                var row = new XElement(SubMachineNs + "SubMachine",
                    new XAttribute(References + "Id", $"channel-{i}"),
                    new XElement(SubMachineNs + "ApproachRule", Id("ApproachRule")),
                    new XElement(SubMachineNs + "Channel", Id("Channel")),
                    EmptyChannelRules("DetailedApproachRules", i),
                    EmptyChannelRules("DetailedReturnRules", i),
                    new XElement(SubMachineNs + "GUID", Guid.NewGuid().ToString("D")),
                    new XElement(SubMachineNs + "Name", (string?)validated.Attribute("Caption") ?? (string)validated.Attribute("ID")!),
                    new XElement(SubMachineNs + "OriginG54", new XAttribute(References + "Id", $"channel-origin-{i}"),
                        new XElement(SubMachineNs + "Convention", "EulerXYZ"),
                        new XElement(SubMachineNs + "Rotation", Enumerable.Repeat(0, 4)
                            .Select(value => new XElement(PrimitiveArrays + "float", value))),
                        new XElement(SubMachineNs + "RotationD", Enumerable.Repeat(0, 4)
                            .Select(value => new XElement(PrimitiveArrays + "double", value))),
                        new XElement(SubMachineNs + "Translation", "xyz".Select(key =>
                            new XElement(Unity + key.ToString(), Offset(char.ToUpperInvariant(key).ToString()))))),
                    new XElement(SubMachineNs + "OriginG54BaseNode", Link("OriginG54BaseNode")),
                    new XElement(SubMachineNs + "OwnerGUID", mechanismGuid),
                    new XElement(SubMachineNs + "ReturnRule", Id("ReturnRule")),
                    new XElement(SubMachineNs + "ToolAxisID", Link("ToolAxisID")),
                    new XElement(SubMachineNs + "ToolNode", Link("ToolNode", allowConnector: true)),
                    new XElement(SubMachineNs + "WrkNode", Link("WrkNode", allowConnector: true)),
                    new XElement(SubMachineNs + "XAxisID", Link("XAxisID")),
                    new XElement(SubMachineNs + "YAxisID", Link("YAxisID")),
                    new XElement(SubMachineNs + "ZAxisID", Link("ZAxisID")));
                // InverseAutoLCS has no corresponding member on the project SubMachine.
                if (validated.Element("InverseAutoLCS") != null)
                    remaining.Add(path + ".inverseAutoLcs");
                list.Add(row);
            }

            (string Id, string Kind)? ResolveNode(string id)
            {
                if (kinds.TryGetValue(id, out var authoredKind)) return (id, authoredKind);
                if (FindObject(id, allowConnector: true) is not { } entry) return null;
                if (swissAxes.ContainsKey(id) && ArchiveAxis(entry.Element, index) is { } axisParameters &&
                    Child(axisParameters, "Address") != null)
                    return (id, id is "AxisB" or "AxisC1" or "AxisC2" ? "rotary" : "linear");
                return (id, "fixed");
            }
        }

        if (hasCollisions)
        {
            var list = root.Element(AssemblyNs + "IgnoreCollisionDataList")!;
            int position = 0;
            // Scheme generation has already validated symmetric duplicates,
            // model ownership and the explicit descendant flags.
            foreach (var pair in collisions.EnumerateArray())
            {
                string first = pair.GetProperty("node1").GetString()!;
                string second = pair.GetProperty("node2").GetString()!;
                var firstGuid = Find(first, allowConnector: false);
                var secondGuid = Find(second, allowConnector: false);
                if (firstGuid is null || secondGuid is null || firstGuid == secondGuid)
                    remaining.Add($"collisionPairs[{position}]");
                else
                    list.Add(new XElement(AssemblyNs + "IgnoredCollisionData",
                        new XElement(AssemblyNs + "FirstNodeGuid", firstGuid),
                        new XElement(AssemblyNs + "FirstNodeWithChildren", Children("withChildren1")),
                        new XElement(AssemblyNs + "SecondNodeGuid", secondGuid),
                        new XElement(AssemblyNs + "SecondNodeWithChildren", Children("withChildren2"))));
                position++;

                bool Children(string key) => pair.TryGetProperty(key, out var field) && field.GetBoolean();
            }
        }
        return remaining.ToArray();
    }

    private static XElement EmptyChannelRules(string name, int i) =>
        new(SubMachineNs + name, new XAttribute(References + "Id", $"channel-{name}-{i}"),
            new[] { "MillAxial", "MillLCS", "MillRadial", "MillTCPM", "TurnAxial", "TurnRadial" }
                .Select(rule => new XElement(SubMachineNs + rule, "")));

    private sealed record ArchiveChannelObject(XElement Element, string Name, string Guid, bool IsConnector, string MechanismGuid);

    private static IEnumerable<ArchiveChannelObject> ArchiveChannelObjects(XElement owner,
        Dictionary<string, XElement> index)
    {
        var ownerGuid = Child(owner, "GUID")?.Value ?? "";
        IEnumerable<XElement> nodes = (Child(owner, "Nodes")?.Elements() ?? [])
            .Select(value => Resolve(value, index));
        // A linked part can own a real socket, image or collision pair. Only
        // the command donor is in Nodes, so keep both sets in the GUID index.
        var clones = (Child(owner, "m_ClonedNodes")?.Elements() ?? [])
            .SelectMany(entry => Child(entry, "Value")?.Elements() ?? []);
        nodes = nodes.Concat(clones.Select(value => Resolve(value, index))).Distinct();
        foreach (var part in nodes)
        {
            if (Child(part, "Name") is { } name && Child(part, "GUID") is { } guid)
                yield return new(part, name.Value, guid.Value, false, ownerGuid);
            foreach (var socket in Child(part, "ConnectionPlaces")?.Elements() ?? [])
            {
                var connector = Resolve(socket, index);
                if (Child(connector, "Caption") is { } caption && Child(connector, "GUID") is { } socketGuid &&
                    Child(connector, "ConnectorApplication") is { } application && !ChannelNil(application))
                    yield return new(connector, caption.Value, socketGuid.Value, true, ownerGuid);
            }
        }
    }

    private static bool ChannelNil(XElement element) => (string?)element.Attribute(Instance + "nil") is "true" or "1";

    private static XElement? ArchiveAxis(XElement part, Dictionary<string, XElement> index) =>
        Child(part, "AxisParameters") is { } axis && (!ChannelNil(axis) || axis.Attribute(References + "Ref") != null)
            ? Resolve(axis, index) : null;

    private static string RequiredGuid(XElement? element) =>
        Guid.TryParse(element?.Value, out _) ? element!.Value : throw new McpException("MMA_CHANNEL_OWNER");

    internal static object DescribeArchiveChannels(XElement root)
    {
        var index = Objects(root);
        var owners = (Child(root, "Mechanisms")?.Elements() ?? []).Select(owner => Resolve(owner, index)).ToArray();
        var targets = owners.SelectMany(owner => ArchiveChannelObjects(owner, index))
            .DistinctBy(entry => entry.Element).ToLookup(entry => entry.Guid, StringComparer.OrdinalIgnoreCase);
        var mechanismOwners = owners.Where(owner => Child(owner, "GUID") != null)
            .ToLookup(owner => Child(owner, "GUID")!.Value, StringComparer.OrdinalIgnoreCase);
        var submachines = Rows("SubMachines").Select(row =>
        {
            string? Read(string key) => Child(row, key)?.Value;
            var ownerGuid = Read("OwnerGUID");
            var owner = ownerGuid == null ? [] : mechanismOwners[ownerGuid].Take(2).ToArray();
            var transform = Child(row, "OriginG54");
            if (transform != null && (!ChannelNil(transform) || transform.Attribute(References + "Ref") != null))
                transform = Resolve(transform, index);
            return new
            {
                type = row.Attribute(Instance + "type") == null ? row.Name.LocalName : TypeName(row),
                name = Read("Name"), guid = Read("GUID"), ownerGuid, owner = owner is [var match] ? Child(match, "Caption")?.Value : null,
                channel = int.TryParse(Read("Channel"), NumberStyles.None, CultureInfo.InvariantCulture, out int channel) ? (int?)channel : null,
                links = ChannelLinks.Append("UAxisID").Where(key => !string.IsNullOrEmpty(Read(key)))
                    .ToDictionary(key => key, key => DescribeGuid(Read(key))),
                originG54 = new
                {
                    convention = Child(transform, "Convention")?.Value,
                    translation = "xyz".Select(key => Number(Child(Child(transform, "Translation"), key.ToString()))).ToArray(),
                    rotation = (Child(transform, "RotationD") ?? Child(transform, "Rotation"))?.Elements().Select(Number).ToArray()
                },
                approach = Read("ApproachRule"), retract = Read("ReturnRule"),
                detailedApproach = Rules("DetailedApproachRules"), detailedRetract = Rules("DetailedReturnRules")
            };

            Dictionary<string, string>? Rules(string key) =>
                Child(row, key) is { } rules && (!ChannelNil(rules) || rules.Attribute(References + "Ref") != null)
                    ? Resolve(rules, index).Elements().ToDictionary(element => element.Name.LocalName, element => element.Value)
                    : null;
        }).ToArray();

        var collisionPairs = Rows("IgnoreCollisionDataList").Select(row => Collision(row, false))
            .Concat(Rows("IgnoreCollisionList").Select(row => Collision(row, true))).ToArray();
        return new { submachines, collisionPairs };

        IEnumerable<XElement> Rows(string key) => (Child(root, key)?.Elements() ?? []).Select(row => Resolve(row, index));

        object Collision(XElement row, bool legacy) => new
        {
            node1 = DescribeGuid(legacy ? SideGuid(row, "First") : Child(row, "FirstNodeGuid")?.Value),
            node2 = DescribeGuid(legacy ? SideGuid(row, "Second") : Child(row, "SecondNodeGuid")?.Value),
            withChildren1 = Flag(Child(row, "FirstNodeWithChildren")),
            withChildren2 = Flag(Child(row, "SecondNodeWithChildren")),
            legacy
        };

        string? SideGuid(XElement row, string side) =>
            Child(row, side + "Node") is { } node && (!ChannelNil(node) || node.Attribute(References + "Ref") != null)
                ? Child(Resolve(node, index), "GUID")?.Value : null;

        object DescribeGuid(string? guid)
        {
            var found = guid == null ? [] : targets[guid].Take(2).ToArray();
            return new
            {
                guid, name = found is [var match] ? match.Name : null,
                mechanismGuid = found is [var target] ? target.MechanismGuid : null,
                kind = found is [var unique] ? unique.IsConnector ? "connector" : "node" : null,
                status = found.Length switch { 0 => "unresolved", 1 => "resolved", _ => "ambiguous" }
            };
        }

        static bool? Flag(XElement? element) => element?.Value switch { "true" or "1" => true, "false" or "0" => false, _ => null };

        static double? Number(XElement? element) =>
            double.TryParse(element?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                ? number : null;
    }
}
