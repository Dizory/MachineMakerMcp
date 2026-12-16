using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed partial class AssemblyArchive
{
    internal sealed record GraphSync(Dictionary<int, ArchiveSource> Sources, string[] Omitted, bool HasStaleSource, object Report);

    // Check snapshots before graph edits add assets. The XML digest and the
    // asset set bind every mechanism in the same archive, including neighbours.
    private Dictionary<int, ArchiveSource> VerifiedSources(int editedIndex, GraphTable graph)
    {
        var result = new Dictionary<int, ArchiveSource>();
        var count = mechanism ? 1 : Child(xml.Root, "Mechanisms")!.Elements().Count();
        for (int i = 0; i < count; i++)
            if (i != editedIndex && CopySource(i) is { } source) result[i] = source;
        graph.StartProjection();
        return result;
    }

    private GraphSync PrepareGraphSync(int index, Dictionary<int, ArchiveSource> sources, string? issue)
    {
        XElement[] owners = mechanism ? [xml.Root!] : Child(xml.Root, "Mechanisms")!.Elements().ToArray();
        var owner = Resolve(owners[index], Objects(xml.Root!));
        Child(owner, "AdditionalData")?.Elements().Where(IsGraphRecipe).Remove();
        var omitted = new List<string>();
        var source = sources.GetValueOrDefault(index);
        if (source != null)
        {
            var built = new ArchiveGraph.Built(xml.Root!, [], []) { Sources = { [index] = source } };
            WriteGraphRecipes(built, owners);
        }
        else if (files.Remove(ArchiveSource.Entry(index))) omitted.Add(ArchiveSource.Entry(index));
        if (source?.CompiledScheme == null && files.Remove(ArchiveSource.SchemeEntry(index)))
            omitted.Add(ArchiveSource.SchemeEntry(index));
        bool stale = Enumerable.Range(0,owners.Length).Any(i => files.ContainsKey(ArchiveSource.Entry(i)) && !sources.ContainsKey(i));
        return new(sources, omitted.ToArray(), stale, new
        {
            index, status = source == null ? "nativeOnly" : source.CompiledScheme == null ? "definition" : "definitionAndXml",
            reason = issue, preservedMechanisms = sources.Keys.Where(k => k != index).Order().ToArray(),
            scheme = source?.Draft
        });
    }

    private void SaveGraphSources(GraphSync sync)
    {
        if (sync.Sources.Count == 0) return;
        string hash = Hash(files[description]), models = ArchiveSource.ModelSet(files);
        foreach (var (ordinal, source) in sync.Sources)
        {
            files[ArchiveSource.Entry(ordinal)] = source.Encode(hash, models);
            if (source.CompiledScheme != null) files[ArchiveSource.SchemeEntry(ordinal)] = source.CompiledScheme;
        }
    }

    private sealed partial class GraphTable
    {
        private readonly ArchiveSource? originalSource;
        private JsonObject? envelope;
        private JsonArray Nodes => envelope!["definition"]!["nodes"]!.AsArray();
        private JsonObject Bindings => envelope!["bindings"]!.AsObject();
        private readonly HashSet<string> changedRoots = new(StringComparer.Ordinal);
        internal string? ProjectionIssue { get; private set; }

        internal void StartProjection()
        {
            if (originalSource == null) { ProjectionIssue = "noVerifiedSource"; return; }
            if (originalSource.FixedPose != null || originalSource.RotaryDrivers.Length != 0 || originalSource.CoupledDrives != null)
            { ProjectionIssue = "projectedDrive"; return; }
            var json = JsonNode.Parse(originalSource.Encode("",""))!.AsObject();
            if (json["definition"]?["nodes"] is not JsonArray)
            { ProjectionIssue = "implicitTemplate"; return; }
            envelope = json;
        }

        private static string TextOf(JsonObject n, string key) => n[key]?.GetValue<string>() ?? throw Error("GRAPH_SYNC_FIELD: " + key);
        private static bool Recoverable(Exception ex) => ex is McpException or JsonException or InvalidOperationException
            or ArgumentException or FormatException or InvalidDataException or KeyNotFoundException or OverflowException;

        private void StopProjection(Exception ex)
        {
            envelope = null;
            ProjectionIssue = ex is McpException ? ex.Message.Split(':')[0] : "invalidProjection";
        }

        private void ProjectEdit(string op, GraphTable donor, HashSet<XElement> parts, Link[] roots,
            XElement? target, string prefix, JsonElement addresses)
        {
            if (envelope == null) return;
            try
            {
                if (donor != this) donor.StartProjection();
                if (donor.envelope == null) throw Error("GRAPH_DONOR_SOURCE");
                var names = parts.Select(p => NameOf(p) ?? throw Error("GRAPH_SYNC_NAME")).ToHashSet(StringComparer.Ordinal);
                var heads = roots.Select(r => NameOf(r.Child)!).ToHashSet(StringComparer.Ordinal);
                var byId = donor.Nodes.OfType<JsonObject>().ToDictionary(n => TextOf(n,"id"),StringComparer.Ordinal);
                if (names.Any(id => !byId.ContainsKey(id))) throw Error("GRAPH_SYNC_GENERATED_BRANCH");
                // Tools and workpieces live on sockets, not in the native Nodes array.
                foreach (var (id,n) in byId)
                    if ((string?)n["kind"] is "tool" or "workpiece" && names.Contains(TextOf(n,"parent"))) names.Add(id);
                if (op == "remove")
                {
                    foreach (string id in names)
                    {
                        donor.Nodes.Remove(byId[id]);
                        Bindings.Remove(id);
                        changedRoots.Remove(id);
                    }
                    return;
                }
                string parent = NameOf(target!) ?? throw Error("GRAPH_SYNC_TARGET");
                var axisMap = addresses.ValueKind == JsonValueKind.Object
                    ? addresses.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string,string>();
                foreach (var (id, node) in byId.Where(p => names.Contains(p.Key)))
                {
                    var item = op == "move" ? node : node.DeepClone().AsObject();
                    if (op != "move")
                    {
                        if (Nodes.Count >= 512) throw Error("GRAPH_SYNC_NODE_LIMIT");
                        item["id"] = prefix + id;
                        if (item["address"] is JsonValue addr && axisMap.TryGetValue(addr.GetValue<string>(), out var next))
                            item["address"] = next;
                        if (item["parameterId"] is JsonValue parameter) item["parameterId"] = prefix + parameter.GetValue<string>();
                        foreach (var key in new[] { "parent","spindleAxis","toolAxis","xAxis","yAxis","zAxis" })
                            Remap(item,key);
                        if (item["drive"] is JsonObject drive) Remap(drive,"source");
                        if (donor.Bindings[id] is { } binding) Bindings.Add(prefix + id,binding.DeepClone());
                        Nodes.Add(item);
                    }
                    if (heads.Contains(id))
                    {
                        item["parent"] = parent;
                        changedRoots.Add(prefix + id);
                    }
                    void Remap(JsonObject targetObject,string key)
                    {
                        if (targetObject[key] is JsonValue value && value.TryGetValue<string>(out string? old) && names.Contains(old))
                            targetObject[key] = prefix + old;
                    }
                }
            }
            catch (Exception ex) when (Recoverable(ex)) { StopProjection(ex); }
        }

        private static bool Nearly(double[] a, double[] b) =>
            a.Length == b.Length && a.Zip(b).All(pair => Math.Abs(pair.First - pair.Second) < 1e-8);

        private ArchiveSource SnapshotSource() => ArchiveSource.ParseRecipe(envelope!.DeepClone().AsObject(), null, 0);

        private void AlignMounts(CancellationToken token)
        {
            var links = Incoming();
            var view = SnapshotSource().PreviewTree();
            var parameters = view.Nodes.ToDictionary(n => n.Id);
            var authored = Nodes.OfType<JsonObject>().ToDictionary(n => TextOf(n,"id"));
            var data = new Dictionary<string, byte[]>();
            foreach (var id in changedRoots)
            {
                token.ThrowIfCancellationRequested();
                var part = SelectNode(id);
                var edge = links[part];
                var node = parameters[id];
                var parent = parameters[NameOf(edge.Parent)!];
                if (parent.Id != node.Parent) throw Error("GRAPH_SYNC_PARENT");
                // Native local = parent basis * output port * node * inverse axis basis.
                var port = KinematicPoses.Multiply(KinematicXml.Basis(parent), LocationOf(edge.Outlet));
                var local = KinematicPoses.Multiply(port,
                    KinematicPoses.Multiply(LocationOf(part),KinematicXml.InverseBasis(node)));
                var reference = KinematicPoses.JointMatrix(node,0,false);
                if (Nearly(reference,local)) continue;
                var item = authored[id];
                if ((node.Kind == "fixed" || !Rotated(local)) && node.OriginExpressions == null)
                {
                    item["origin"] = new JsonArray(local[3],local[7],local[11]);
                    if (node.Kind == "fixed")
                        item["rotation"] = JsonSerializer.SerializeToNode(KinematicSolveBake.Euler(local));
                }
                else
                {
                    var offset = KinematicPoses.Multiply(local, MillingGeometryKinematics.Inverse(reference));
                    string mount = id + "Mount";
                    if (parameters.ContainsKey(mount) || authored.ContainsKey(mount)) throw Error("GRAPH_SYNC_MOUNT");
                    Nodes.Add(new JsonObject { ["kind"]="fixed", ["id"]=mount, ["parent"]=parent.Id,
                        ["origin"]=new JsonArray(offset[3],offset[7],offset[11]),
                        ["rotation"]=JsonSerializer.SerializeToNode(KinematicSolveBake.Euler(offset)) });
                    item["parent"] = mount;
                }
            }

            // Images originally expressed in a common assembly frame must travel
            // with their native part. Rebind the saved local OSD, undoing the
            // rotary basis just once. Preserve unmodified local images verbatim.
            var changed = new HashSet<string>(changedRoots,StringComparer.Ordinal);
            foreach (var node in view.Nodes)
            {
                token.ThrowIfCancellationRequested();
                if (node.Parent != null && changed.Contains(node.Parent)) changed.Add(node.Id);
                if (!changed.Contains(node.Id) || node.Image == null || node.Image.Frame == "local") continue;
                if (data.Count == 0)
                    foreach (var pair in archive.files.Where(p => Asset(Key(p.Key)) && p.Key.EndsWith(".osd",StringComparison.OrdinalIgnoreCase)))
                        data.TryAdd(Hash(pair.Value),pair.Value);
                var binding = Bindings[node.Id]!.AsObject();
                byte[] saved = data[TextOf(binding,"assetSha256")];
                var image = authored[node.Id]["image"]!.AsObject();
                image["frame"] = "local";
                binding.Remove("matrix");
                if (node.Kind == "rotary" && node.Direction is not [0,0,1])
                {
                    saved = OsdRigid.Apply(saved,KinematicXml.Basis(node), token);
                    binding["matrix"] = JsonSerializer.SerializeToNode(OsdExchange.Read(saved,token,out _).matrixRowMajor);
                }
                image["sha256"] = Hash(saved);
            }

            static bool Rotated(double[] m) => new[] {0,1,2,4,5,6,8,9,10}.Any(i =>
                Math.Abs(m[i] - (i is 0 or 5 or 10 ? 1 : 0)) > 1e-8);
        }

        internal async Task<ArchiveSource?> FinishProjection(CancellationToken token)
        {
            if (envelope == null) return null;
            var folder = StepImageDirectory.CreateKinematicDraft();
            try
            {
                AlignMounts(token);
                var source = SnapshotSource();
                var definition = archive.ExtractSource(SnapshotSource(),folder,token);
                var view = source.PreviewTree();
                if (view.Nodes.Length > 512) throw Error("GRAPH_SYNC_NODE_LIMIT");
                var guid = Guid.Parse(RequiredGuid(Child(unit,"GUID")));
                bool ch = archive.files.Keys.Any(k => Asset(Key(k)) && k.EndsWith(".ch",StringComparison.OrdinalIgnoreCase));
                (source.Draft,source.CompiledScheme) = await OsdTools.CompileArchiveScheme(definition,guid,ch,token);
                return source;
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                StopProjection(ex);
                return null;
            }
            finally { folder.Cleanup(); }
        }
    }
}
