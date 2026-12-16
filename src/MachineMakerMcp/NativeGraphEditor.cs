using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "edit_native_graph", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Изменить структуру .mma/.mmm без пересоздания фирменных классов. edits=[{op:'move',node:'Slide',parent:'Base'},{op:'clone',node:'Arm',parent:'Base',prefix:'R_',addresses:{X:'X2'}},{op:'remove',node:'Old'}]. Для вставки ветви из другого архива op:'insert', donor:{path,sourceSha256,index?}, node обозначает корень ветви донора. Узлы задаются именем, NodeSCTypeId или #идентификатором graph.json. frame — 16 чисел матрицы установки на родителе по строкам. Исходный файл сохраняется.")]
    public static async Task<string> EditNativeGraph(string path, string sourceSha256, JsonElement edits,
        CancellationToken cancellationToken, int index = 0, bool regeneratePreview = false,
        [Description("Требовать синхронные definition и XML для изменённого механизма. Отклонить правку, если однозначная проекция недоступна.")] bool requireSynchronized = false)
    {
        if (string.IsNullOrWhiteSpace(sourceSha256)) throw new ModelContextProtocol.McpException("MMA_DIGEST_MISMATCH");
        var (data, original) = await AssemblyArchive.NativeLoad(path, sourceSha256, cancellationToken);
        return await data.EditGraph(original, index, edits, regeneratePreview, cancellationToken, requireSynchronized);
    }
}

internal sealed partial class AssemblyArchive
{
    // DataContract stores the first encounter of an object in full. Depending on the
    // topology that can be a socket's Owner, a map key or a member of Nodes. Work
    // with an identity table, then emit the definition at its new first encounter.
    private sealed partial class GraphTable
    {
        private static readonly XName Id = References + "Id", Ref = References + "Ref";
        private static readonly XName Nil = Instance + "nil";
        private readonly Dictionary<string, XElement> table;
        private readonly XElement root, unit, list;
        private readonly AssemblyArchive archive;
        private readonly HashSet<string> deleted = new(StringComparer.Ordinal);
        private readonly HashSet<string> deletedGuids = new(StringComparer.OrdinalIgnoreCase);
        private int serial;
        private static string KeyOf(XElement item) => (string?)item.Attribute(Ref) ?? (string?)item.Attribute(Id)
            ?? throw Error("GRAPH_EXPECTED_REFERENCE: " + item.Name.LocalName);
        private static XElement Need(XElement? item, string field) => Child(item, field) ?? throw Error("GRAPH_FIELD: " + field);
        private static XElement Edge(XName name, string key) =>
            new(name, new XAttribute(Ref, key), new XAttribute(Nil, "true"));
        private static IEnumerable<XElement> Refs(XElement item) => item.DescendantsAndSelf().Where(e => e.Attribute(Ref) != null);
        private XElement Follow(XElement edge) => edge.Attribute(Ref) is { } r ?
            table.TryGetValue(r.Value, out var item) ? item : throw Error("GRAPH_MISSING_REFERENCE") : edge;
        private XElement? Field(XElement item, string key) =>
            Child(item, key) is { } member && (member.Attribute(Ref) != null || !ChannelNil(member)) ? Follow(member) : null;
        private IEnumerable<(XElement Master, XElement Follower)> DrivePairs()
        {
            foreach (var row in Child(unit, "m_ClonedNodes")?.Elements() ?? [])
                foreach (var follower in Follow(Need(row, "Value")).Elements())
                    yield return (Follow(Need(row, "Key")), Follow(follower));
        }
        private XElement[] Parts => list.Elements().Select(Follow).Concat(DrivePairs().Select(p => p.Follower)).ToArray();
        private static XElement? Label(XElement part, string key) =>
            Child(Child(Child(part, "Parameters")?.Elements().FirstOrDefault(e => Child(e, "Key")?.Value == key), "Value"), "Value");
        private static string? NameOf(XElement item) => Label(item, "NodeSCTypeId")?.Value ?? Child(item, "Name")?.Value;
        private static IEnumerable<XElement> NamedGuids(XElement node) => node.Descendants()
            .Where(e => e.Name.LocalName == "GUID" && !e.HasElements && Guid.TryParse(e.Value, out _));

        internal GraphTable(AssemblyArchive source, int index)
        {
            archive = source;
            root = new XElement(source.xml.Root!);
            table = Objects(root);
            if (table.Count > 65536 || table.Keys.Any(k => k.Length is 0 or > 256)) throw Error("GRAPH_SIZE");
            foreach (var obj in table.Values)
            {
                if (obj == root || obj.Attribute(Instance + "type") is not { } type) continue;
                int separator = type.Value.IndexOf(':');
                if (separator <= 0) continue;
                string prefix = type.Value[..separator];
                if (obj.GetNamespaceOfPrefix(prefix) is { } ns)
                    obj.SetAttributeValue(XNamespace.Xmlns + prefix, ns.NamespaceName);
                else throw Error("GRAPH_TYPE_PREFIX");
            }
            foreach (var obj in table.Values.Where(x => x != root).Reverse())
                obj.ReplaceWith(Edge(obj.Name, KeyOf(obj)));
            var owners = source.mechanism ? [root] : Need(root, "Mechanisms").Elements().Select(Follow).ToArray();
            if ((uint)index >= (uint)owners.Length) throw Error("MECHANISM_INDEX");
            unit = owners[index];
            originalSource = source.CopySource(index);
            list = Need(unit, "Nodes");
            if (Parts.Length is 0 or > 4096 || Parts.Distinct().Count() != Parts.Length) throw Error("GRAPH_NODES");
        }

        private XElement SelectNode(string id) => Parts.Where(p => id.StartsWith('#') ? KeyOf(p) == id[1..] :
            NameOf(p) == id || Child(p, "Name")?.Value == id).Take(2).ToArray() is [var match]
                ? match : throw Error("GRAPH_NODE_NOT_UNIQUE: " + id);

        // Only a directed, unambiguous incoming edge can be detached. The two
        // sockets and the connection are independent objects in the wire graph.
        private sealed record Link(XElement Parent, XElement Outlet, XElement Connection, XElement Inlet, XElement Child);
        private Dictionary<XElement, Link> Incoming()
        {
            var parts = Parts.ToHashSet();
            var incoming = new Dictionary<XElement, Link>();
            foreach (var p in parts)
            {
                var ports = Need(p, "ConnectionPlaces");
                foreach (var socket in ports.Elements().Select(Follow))
                {
                    if (Field(socket, "Owner") != p) throw Error("GRAPH_SOCKET_OWNER");
                    if (Field(socket, "Connection") is not { } joint || Field(joint, "Child") != socket) continue;
                    var outlet = Follow(Need(joint, "Parent"));
                    var parent = Follow(Need(outlet, "Owner"));
                    if (!parts.Contains(parent)) continue; // external cell coupling
                    if (parent == p || Field(outlet, "Connection") != joint ||
                        !Need(parent, "ConnectionPlaces").Elements().Any(e => Follow(e) == outlet) ||
                        !incoming.TryAdd(p, new(parent, outlet, joint, socket, p))) throw Error("GRAPH_ENDPOINTS");
                }
            }
            foreach (var p in parts)
            {
                var seen = new HashSet<XElement>();
                for (var n = p; incoming.TryGetValue(n, out var link); n = link.Parent)
                    if (!seen.Add(n)) throw Error("GRAPH_CYCLE");
            }
            return incoming;
        }

        private static HashSet<XElement> Descendants(XElement start, Dictionary<XElement, Link> links)
        {
            var children = links.Values.ToLookup(l => l.Parent, l => l.Child);
            var result = new HashSet<XElement> { start };
            var queue = new Queue<XElement>();
            queue.Enqueue(start);
            while (queue.TryDequeue(out var part))
                foreach (var child in children[part]) if (result.Add(child)) queue.Enqueue(child);
            return result;
        }

        private static void Frame(XElement port, JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Undefined) return;
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 16 ||
                value.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out double x) || !double.IsFinite(x)))
                throw Error("GRAPH_FRAME");
            var m = value.Deserialize<double[]>()!;
            if (!AssemblyTools.IsRigid(m)) throw Error("GRAPH_FRAME");
            var location = Need(port, "Location");
            if (location.Attribute(Ref) != null || location.Attribute(Id) != null) throw Error("GRAPH_SHARED_FRAME");
            var pose = Pose(location.Name, m);
            foreach (string field in new[] { "Matrix", "Position", "Rotation", "Scale" })
            {
                var actual = Need(location, field);
                foreach (var item in Need(pose, field).Elements())
                    Need(actual, item.Name.LocalName).Value = item.Value;
            }
        }

        private IEnumerable<XElement> AssociatedRows(HashSet<XElement> branch)
        {
            foreach (var row in Child(unit, "JointsDirections")?.Elements() ?? [])
                if (branch.Contains(Follow(Need(row, "Key")))) yield return row;
            foreach (var row in Child(unit, "Connectors")?.Elements() ?? [])
                if (Field(Follow(row), "Owner") is { } owner && branch.Contains(owner)) yield return row;
            foreach (var row in Child(unit, "m_ClonedNodes")?.Elements() ?? [])
                if (branch.Contains(Follow(Need(row, "Key")))) yield return row;
        }

        private void Detach(Link[] roots, HashSet<XElement> branch, XElement? destination, JsonElement frame)
        {
            if (destination != null && branch.Contains(destination)) throw Error("GRAPH_CYCLE");
            foreach (var link in roots)
            {
                var slot = Need(link.Parent, "ConnectionPlaces").Elements().Single(e => Follow(e) == link.Outlet);
                slot.Remove();
                if (destination == null) continue;
                Need(destination, "ConnectionPlaces").Add(slot);
                Need(link.Outlet, "Owner").SetAttributeValue(Ref, KeyOf(destination));
                Frame(link.Outlet, frame);
            }
            if (destination != null) return;
            foreach (var row in AssociatedRows(branch).ToArray()) row.Remove();
            foreach (var member in list.Elements().Where(e => branch.Contains(Follow(e))).ToArray()) member.Remove();
            foreach (var part in branch.Concat(roots.Select(l => l.Outlet)).Concat(roots.Select(l => l.Connection))
                .Concat(branch.SelectMany(p => Need(p, "ConnectionPlaces").Elements().Select(Follow))))
            {
                deleted.Add(KeyOf(part));
                foreach (var id in NamedGuids(part)) deletedGuids.Add(id.Value);
            }
        }

        private string Fresh()
        {
            string key;
            do key = "mc" + (++serial).ToString(CultureInfo.InvariantCulture); while (table.ContainsKey(key));
            return key;
        }

        private void CopyBranch(GraphTable donor, Link[] roots, HashSet<XElement> branch, XElement destination,
            string prefix, JsonElement addresses, JsonElement frame)
        {
            if (branch.Count + Parts.Length > 4096) throw Error("GRAPH_SIZE");
            var external = donor.Parts.Except(branch).Append(donor.unit).ToHashSet();
            var owned = new HashSet<XElement>();
            var outlets = roots.Select(l => l.Outlet).ToHashSet();
            var queue = new Queue<XElement>(branch.Concat(outlets));
            var rows = donor.AssociatedRows(branch).ToArray();
            foreach (var edge in rows.SelectMany(Refs)) queue.Enqueue(donor.Follow(edge));
            while (queue.TryDequeue(out var current))
            {
                if (external.Contains(current) || !owned.Add(current)) continue;
                if (owned.Count + table.Count > 65536) throw Error("GRAPH_SIZE");
                foreach (var edge in Refs(current)) queue.Enqueue(donor.Follow(edge));
            }
            var map = owned.ToDictionary(KeyOf, _ => Fresh(), StringComparer.Ordinal);
            var guids = owned.SelectMany(NamedGuids).Select(x => x.Value).Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g, _ => Guid.NewGuid().ToString(), StringComparer.OrdinalIgnoreCase);
            var axisMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (addresses.ValueKind != JsonValueKind.Undefined)
            {
                if (addresses.ValueKind != JsonValueKind.Object) throw Error("GRAPH_ADDRESSES");
                foreach (var entry in addresses.EnumerateObject())
                {
                    var value = KinematicTree.ReadText(entry.Value, "addresses");
                    KinematicTree.CheckId(value, "address");
                    if (!axisMap.TryAdd(entry.Name, value)) throw Error("GRAPH_ADDRESSES");
                }
            }
            var axes = Parts.Select(p => Field(p, "AxisParameters")).OfType<XElement>().Distinct().ToArray();
            int number = axes.Select(a => int.TryParse(Child(a, "Id")?.Value, out var i) ? i : 0).DefaultIfEmpty().Max();
            var occupied = axes.Select(a => Child(a, "Address")?.Value).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var commands = donor.list.Elements().Select(donor.Follow).Where(branch.Contains).ToArray();
            var axisValues = branch.Select(p => donor.Field(p, "AxisParameters")).OfType<XElement>().ToHashSet();
            var numbers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var allocated = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var axis in commands.Select(p => donor.Field(p, "AxisParameters")).OfType<XElement>().Distinct())
            {
                string address = Need(axis, "Address").Value;
                string next = axisMap.GetValueOrDefault(address, address);
                if (!occupied.Add(next) || !allocated.TryAdd(address, next)) throw Error("GRAPH_ADDRESS_CONFLICT: " + next);
                if (number == int.MaxValue) throw Error("GRAPH_AXIS_NUMBER");
                numbers.Add(address, ++number);
            }
            if (axisMap.Keys.Except(allocated.Keys, StringComparer.OrdinalIgnoreCase).Any()) throw Error("GRAPH_ADDRESSES");

            var names = Parts.Select(NameOf).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var clones = new Dictionary<XElement, XElement>();
            var images = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string imagePrefix = "Images\\graph-" + Guid.NewGuid().ToString("N") + "-";
            var donorFiles = donor.archive.files.ToDictionary(p => Key(p.Key), p => p.Value, StringComparer.OrdinalIgnoreCase);
            long budget = ArchiveLimit - archive.files.Values.Sum(x => (long)x.Length);
            XElement Copy(XElement original)
            {
                var copy = new XElement(original);
                if (copy.Attribute(Id) is { } id) id.Value = map[id.Value];
                foreach (var edge in Refs(copy))
                {
                    var old = donor.Follow(edge);
                    var remapped = old == donor.unit ? KeyOf(unit) :
                        outlets.Contains(original) && edge.Name.LocalName == "Owner" ? KeyOf(destination) :
                        map.TryGetValue(KeyOf(old), out string? key) ? key :
                        donor == this ? KeyOf(old) : throw Error("GRAPH_EXTERNAL_REFERENCE");
                    edge.SetAttributeValue(Ref, remapped);
                }
                foreach (var leaf in copy.DescendantsAndSelf().Where(e => !e.HasElements && e.Attribute(Ref) == null))
                {
                    if (guids.TryGetValue(leaf.Value, out string? g)) leaf.Value = g;
                    if (leaf.Name.LocalName == "LinkedAxisName" && allocated.TryGetValue(leaf.Value, out var renamed)) leaf.Value = renamed;
                    if (donor == this || leaf.Name.LocalName is not ("FileName" or "CHFileName") || leaf.Value.Length == 0) continue;
                    string path = Key(leaf.Value);
                    if (!Asset(path) || !donorFiles.TryGetValue(path, out var bytes)) throw Error("GRAPH_ASSET");
                    string stem = path[..^Path.GetExtension(path).Length];
                    if (!images.TryGetValue(stem, out var name)) images[stem] = name = imagePrefix + (images.Count + 1);
                    leaf.Value = name + Path.GetExtension(path).ToLowerInvariant();
                    if (archive.files.TryAdd(leaf.Value, bytes) && (budget -= bytes.Length) < 0) throw Error("GRAPH_SIZE");
                }
                return copy;
            }
            foreach (var obj in owned)
            {
                var copy = Copy(obj);
                clones.Add(obj, copy);
                table.Add(KeyOf(copy), copy);
                if (branch.Contains(obj))
                {
                    if (Child(copy, "Name") is { } title) title.Value = prefix + title.Value;
                    if (Label(copy, "NodeSCTypeId") is { } label) label.Value = prefix + label.Value;
                    if (NameOf(copy) is { } name && !names.Add(name)) throw Error("GRAPH_NAME_CONFLICT: " + name);
                }
                if (Label(copy, "ConnectorSCTypeId") is { } connector) connector.Value = prefix + connector.Value;
                if (axisValues.Contains(obj))
                {
                    var address = Need(copy, "Address");
                    if (!numbers.TryGetValue(address.Value, out int assigned)) throw Error("GRAPH_FOLLOWER_AXIS");
                    if (Child(copy, "Id") is { } axisId) axisId.Value = assigned.ToString(CultureInfo.InvariantCulture);
                    address.Value = allocated[address.Value];
                }
            }
            var memberName = list.Elements().First().Name;
            foreach (var part in commands) list.Add(Edge(memberName, KeyOf(clones[part])));
            foreach (var link in roots)
            {
                Frame(clones[link.Outlet], frame);
                var slotName = Need(link.Parent, "ConnectionPlaces").Elements().First(e => donor.Follow(e) == link.Outlet).Name;
                Need(destination, "ConnectionPlaces").Add(Edge(slotName, KeyOf(clones[link.Outlet])));
            }
            foreach (var row in rows) Need(unit, row.Parent!.Name.LocalName).Add(Copy(row));
        }

        internal void Edit(string op, string node, string? parent, string prefix, JsonElement addresses,
            JsonElement frame, GraphTable? from)
        {
            var donor = from ?? this;
            var start = donor.SelectNode(node);
            var links = donor.Incoming();
            if (!links.TryGetValue(start, out var link)) throw Error("GRAPH_ROOT_OR_DETACHED: " + node);
            var branch = Descendants(start, links);
            // A native follower is absent from Nodes, but can be a sibling with
            // its own socket. Copy, reparent or remove the entire command group.
            var pairs = donor.DrivePairs().ToArray();
            foreach (var (master, follower) in pairs)
                if (master == start && !branch.Contains(follower))
                {
                    if (!links.TryGetValue(follower, out var secondary) || secondary.Parent != link.Parent)
                        throw Error("GRAPH_CROSS_BRANCH_DRIVE");
                    branch.UnionWith(Descendants(follower, links));
                }
            if (pairs.Any(p => branch.Contains(p.Master) != branch.Contains(p.Follower)))
                throw Error("GRAPH_CROSS_BRANCH_DRIVE");
            var roots = links.Values.Where(l => branch.Contains(l.Child) && !branch.Contains(l.Parent)).ToArray();
            var target = parent == null ? null : SelectNode(parent);
            if (op == "move" && target != link.Parent)
            {
                // A typed mechanism also holds direct role references outside Nodes.
                // Reparenting such a joint would leave its standard kinematic chain inconsistent.
                var roles = unit.Elements().Where(e => e.Attribute(Ref) != null).Select(Follow).ToHashSet();
                if (branch.Overlaps(roles) || roots.Any(l => roles.Contains(l.Connection)))
                    throw Error("GRAPH_MECHANISM_ROLE: " + node);
            }
            if (op is "move" or "remove") Detach(roots, branch, target, frame);
            else CopyBranch(donor, roots, branch, target!, prefix, addresses, frame);
            ProjectEdit(op, donor, branch, roots, target, prefix, addresses);
            _ = Incoming();
        }

        internal XElement Materialize()
        {
            var emitted = new HashSet<string>();
            if (root.Attribute(Id) != null) emitted.Add(KeyOf(root));
            int size = 0;
            void Emit(XElement holder, int depth)
            {
                if (++size > 500000 || depth >= (archive.version == 2 ? 64 : 160)) throw Error("GRAPH_DEPTH_OR_SIZE");
                if (!holder.HasElements && deletedGuids.Contains(holder.Value)) throw Error("GRAPH_REFERENCED");
                foreach (var entry in holder.Elements().ToArray())
                {
                    var next = entry;
                    if (entry.Attribute(Ref) is { } attr)
                    {
                        if (deleted.Contains(attr.Value)) throw Error("GRAPH_REFERENCED");
                        if (!emitted.Add(attr.Value)) continue;
                        next = Follow(entry);
                        next.Name = entry.Name;
                        var ns = next.Attributes().FirstOrDefault(a => a.IsNamespaceDeclaration && a.Name.LocalName == "xmlns");
                        if (ns != null && ns.Value != next.Name.NamespaceName) ns.Remove();
                        entry.ReplaceWith(next);
                    }
                    Emit(next, depth + 1);
                }
            }
            Emit(root, 0);
            return root;
        }
    }

    internal async Task<string> EditGraph(byte[] original, int index, JsonElement edits, bool preview,
        CancellationToken token, bool requireSynchronized = false)
    {
        if (edits.ValueKind != JsonValueKind.Array || edits.GetArrayLength() is < 1 or > 128) throw Error("GRAPH_EDITS");
        var graph = new GraphTable(this, index);
        var sources = VerifiedSources(index, graph);
        foreach (var edit in edits.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var e = KinematicTree.Fields(edit, "graph edit", "op", "node", "parent", "prefix", "addresses", "frame", "donor");
            bool Has(string key) => e[key].ValueKind != JsonValueKind.Undefined;
            string op = KinematicTree.ReadText(e["op"], "op");
            if (op is not ("move" or "remove" or "clone" or "insert") || Has("donor") != (op == "insert") ||
                Has("parent") != (op != "remove") || op == "remove" && Has("frame") ||
                op is "move" or "remove" && (Has("addresses") || Has("prefix"))) throw Error("GRAPH_OPERATION");
            var prefix = Has("prefix") ? KinematicTree.ReadText(e["prefix"], "prefix") : "";
            if (prefix.Length > 0) KinematicTree.CheckId(prefix, "prefix");
            GraphTable? from = null;
            if (Has("donor"))
            {
                var input = KinematicTree.Fields(e["donor"], "donor", "path", "sourceSha256", "index");
                string sha = KinematicTree.ReadText(input["sourceSha256"], "sourceSha256");
                int ordinal = input["index"].ValueKind == JsonValueKind.Undefined ? 0 :
                    input["index"].ValueKind == JsonValueKind.Number && input["index"].TryGetInt32(out int n) ? n :
                        throw Error("GRAPH_DONOR_INDEX");
                var (donor, _) = await NativeLoad(KinematicTree.ReadText(input["path"], "path"), sha, token);
                if (donor.version != version) throw Error("GRAPH_DONOR_VERSION");
                from = new GraphTable(donor, ordinal);
            }
            graph.Edit(op, KinematicTree.ReadText(e["node"], "node"),
                Has("parent") ? KinematicTree.ReadText(e["parent"], "parent") : null, prefix, e["addresses"], e["frame"], from);
        }
        var updated = await graph.FinishProjection(token);
        if (requireSynchronized && (updated == null || updated.CompiledScheme == null))
            throw Error("GRAPH_SYNC_REQUIRED: " + (graph.ProjectionIssue ?? "XML unavailable"));
        if (updated != null) sources.Add(index, updated);
        xml.Root!.ReplaceWith(graph.Materialize());
        var sync = PrepareGraphSync(index, sources, graph.ProjectionIssue);
        if (files.TryGetValue(Params, out var bytes))
        {
            var data = ReadJson(bytes);
            var refs = Objects(xml.Root!);
            var units = mechanism ? [xml.Root!] : Child(xml.Root, "Mechanisms")!.Elements().Select(n => Resolve(n, refs));
            if (data.ContainsKey("axesCount"))
                data["axesCount"] = units.SelectMany(u => Child(u, "Nodes")?.Elements() ?? [])
                    .Count(n => Child(ArchiveAxis(Resolve(n, refs), refs), "Address") != null);
            files[Params] = JsonSerializer.SerializeToUtf8Bytes(data);
        }
        return await SaveCopy(digest, null, null, token, preview, original, graphEdits: edits.GetArrayLength(), sync: sync);
    }
}
