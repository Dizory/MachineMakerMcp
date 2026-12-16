using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "merge_archive_axis_edits", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Перенести изменения выбранных осей из сохранённой копии XML, .mma или .mmm в исходный механизм MCP с includeScheme. Восстанавливает из оригинала каналы, модели и настройки. Возвращает новый архив одного механизма и XML, без размещения в сборке. Пример addresses=[\"B1\",\"B2\"]. index с нуля.")]
    public static async Task<string> MergeArchiveAxisEdits(string path, string sourceSha256, string editedPath,
        string editedSha256, string[] addresses, CancellationToken cancellationToken, int index = 0, bool? generateCh = null)
    {
        if (addresses is not { Length: > 0 and <= 64 } ||
            addresses.Any(a => a == null || a.Length > 64 || !IsAxisAddress(a)) ||
            addresses.Distinct(StringComparer.OrdinalIgnoreCase).Count() != addresses.Length)
            throw EditorTransferError("ADDRESSES");
        bool mechanism = string.Equals(Path.GetExtension(path), ".mmm", StringComparison.OrdinalIgnoreCase);
        var original = await AssemblyArchive.Load(path, cancellationToken, mechanism);
        byte[] xml = original.RequireCompiledScheme(sourceSha256, index);
        var changes = new JsonObject();
        var diagnostics = new List<object>();
        if (string.Equals(Path.GetExtension(editedPath), ".xml", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(editedSha256)) throw EditorTransferError("EDITED_DIGEST");
            var bytes = await Snapshot(editedPath, editedSha256.ToLowerInvariant(), cancellationToken, ".xml", limit: LinksXmlLimit);
            if (SchemeDigest.Inspect(bytes).Status is "invalid" or "mismatch")
                throw EditorTransferError("EDITED_CONTENT_HASH");
            var before = LoadDraftXml(xml);
            var transfer = BuildEditorAxisTransfer(before, LoadDraftXml(bytes), addresses);
            diagnostics.AddRange(transfer.Diagnostics);
            var machine = EditorTransferMachine(before);
            var byId = addresses.ToDictionary(a => KinematicCollisions.Id(EditorTransferAxis(machine, a)),
                a => EditorTransferValue(EditorTransferAxis(machine, a), "Address")!, StringComparer.Ordinal);
            foreach (var values in transfer.Axes)
            {
                string address = byId[(string)values["id"]];
                var patch = JsonSerializer.SerializeToNode(values)!.AsObject();
                patch.Remove("id");
                if (patch["control"]?.GetValue<string>() == "Continues") patch["control"] = "CNC";
                changes.Add(address, patch);
            }
        }
        else
        {
            var edited = await AssemblyArchive.Load(editedPath, cancellationToken, mechanism);
            changes = original.CompareArchiveAxes(edited, editedSha256, index, addresses);
            diagnostics.Add(new { code = "ARCHIVE_ONLY_SELECTED_AXIS_SETTINGS_TRANSFERRED" });
        }
        if (changes.Count == 0) throw EditorTransferError("NO_AXIS_CHANGES");
        var result = await original.RebuildSource(sourceSha256, index, JsonSerializer.SerializeToElement(changes),
            null, generateCh, cancellationToken);
        var output = JsonNode.Parse(result)!.AsObject();
        output["axisChanges"] = changes;
        output["diagnostics"] = JsonSerializer.SerializeToNode(diagnostics, JsonSerializerOptions.Web);
        return output.ToJsonString();
    }
}

internal sealed partial class AssemblyArchive
{
    internal byte[] RequireCompiledScheme(string sha, int index) =>
        SourceFor(sha, index, out _).CompiledScheme ?? throw Error("SOURCE_SCHEME_MISSING");

    // A copy from the editor can be missing every MCP entry. Match the retained graph
    // by identities, then compare the serialized fields before touching the author's values.
    internal JsonObject CompareArchiveAxes(AssemblyArchive edited, string sha, int index, string[] addresses)
    {
        if (!edited.digest.Equals(sha, StringComparison.OrdinalIgnoreCase)) throw Error("DIGEST_MISMATCH");
        if (version != 2 || edited.version != 2) throw Error("TREE_REQUIRES_V2");
        var oldIds = Objects(xml.Root!);
        var newIds = Objects(edited.xml.Root!);
        var owner = mechanism ? xml.Root! : Resolve(Child(xml.Root, "Mechanisms")!.Elements().ElementAt(index), oldIds);
        var ownerId = RequiredGuid(Child(owner, "GUID"));
        var owners = mechanism ? new[] { edited.xml.Root! } :
            Child(edited.xml.Root, "Mechanisms")!.Elements().Select(n => Resolve(n, newIds));
        var matches = owners.Where(m => RequiredGuid(Child(m, "GUID")) == ownerId).Take(2).ToArray();
        if (matches is not [var counterpart] || TypeName(counterpart) != TypeName(owner))
            throw Error("EDIT_MECHANISM_IDENTITY");

        var changes = new JsonObject();
        foreach (var address in addresses)
        {
            var a = Find(owner, oldIds, address);
            var b = Find(counterpart, newIds, address);
            if (a.Id != b.Id || a.Parent != b.Parent || TypeName(a.Joint) != TypeName(b.Joint) ||
                Child(a.Axis, "Channel")?.Value != Child(b.Axis, "Channel")?.Value ||
                (double?)Child(a.Axis, "Scale") != (double?)Child(b.Axis, "Scale") ||
                (bool?)Child(a.Joint, "IsInverted") != (bool?)Child(b.Joint, "IsInverted") ||
                (bool?)Child(a.Joint, "IsLimitsEnabled") != (bool?)Child(b.Joint, "IsLimitsEnabled"))
                throw Error("EDIT_AXIS_IDENTITY: " + address);
            var patch = new JsonObject();
            foreach (var (member, key) in new[] { ("Min","min"), ("Max","max"), ("Home","home"), ("DesignTimeValue","design") })
                CompareNumber(a.Joint, b.Joint, member, key);
            CompareNumber(a.Axis, b.Axis, "Increment", "increment");
            if (Child(a.Axis, "HasBrake") is { } oldBrake && Child(b.Axis, "HasBrake") is { } newBrake &&
                (bool)oldBrake != (bool)newBrake) patch.Add("hasBrake", (bool)newBrake);
            if (Child(a.Axis, "Control")?.Value != Child(b.Axis, "Control")?.Value)
                patch.Add("control", Child(b.Axis, "Control")?.Value switch
                {
                    "Continues" => "CNC", "Indexed" => "Indexed", "Manual" => "Manual",
                    _ => throw Error("EDIT_CONTROL")
                });
            if (patch.Count > 0) changes.Add(Child(a.Axis, "Address")!.Value, patch);

            void CompareNumber(XElement left, XElement right, string member, string key)
            {
                double oldValue = (double?)Child(left, member) ?? throw Error("EDIT_AXIS_FIELDS");
                double newValue = (double?)Child(right, member) ?? throw Error("EDIT_AXIS_FIELDS");
                if (!double.IsFinite(oldValue) || !double.IsFinite(newValue)) throw Error("EDIT_AXIS_FIELDS");
                if (oldValue != newValue) patch.Add(key, newValue);
            }
        }
        return changes;

        static (string Id, string Parent, XElement Axis, XElement Joint) Find(XElement unit,
            Dictionary<string, XElement> ids, string address)
        {
            var parts = Child(unit, "Nodes")!.Elements().Select(n => Resolve(n, ids))
                .Where(n => string.Equals(Child(ArchiveAxis(n, ids), "Address")?.Value, address,
                    StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (parts is not [var part]) throw Error("EDIT_AXIS_TARGET: " + address);
            var joints = new List<XElement>();
            foreach (var seat in Child(part, "ConnectionPlaces")?.Elements() ?? [])
            {
                var socket = Resolve(seat, ids);
                if (Child(socket, "Connection") is not { } link) continue;
                var joint = Resolve(link, ids);
                if (Child(joint, "Child") is { } child && Resolve(child, ids) == socket) joints.Add(joint);
            }
            if (joints is not [var input] || TypeName(input) is not ("LinearConnection" or "RotaryConnection"))
                throw Error("EDIT_JOINT");
            var upstream = Resolve(Child(input, "Parent"), ids);
            var parent = Resolve(Child(upstream, "Owner"), ids);
            return (RequiredGuid(Child(part, "GUID")), RequiredGuid(Child(parent, "GUID")), ArchiveAxis(part, ids)!, input);
        }
    }

    private static JsonElement PatchMachineSettings(JsonElement input, JsonElement changes)
    {
        var draft = JsonNode.Parse(input.GetRawText())!.AsObject();
        var target = draft["machineSettings"]?.AsObject() ?? new JsonObject();
        var groups = KinematicTree.Fields(changes, "machineSettings", [..KinematicMachineSettings.Groups.Keys, "coolants", "chucks"]);
        foreach (var (group, value) in groups.Where(pair => pair.Value.ValueKind != JsonValueKind.Undefined))
        {
            if (value.ValueKind == JsonValueKind.Null) { target.Remove(group); continue; }
            if (group is "coolants" or "chucks") { target[group] = JsonNode.Parse(value.GetRawText()); continue; }
            var fields = KinematicTree.Fields(value, "machineSettings." + group, KinematicMachineSettings.Groups[group].Select(f => f.Key).ToArray());
            var section = target[group]?.AsObject() ?? new JsonObject();
            foreach (var (key, change) in fields.Where(pair => pair.Value.ValueKind != JsonValueKind.Undefined))
                if (change.ValueKind == JsonValueKind.Null) section.Remove(key);
                else section[key] = JsonNode.Parse(change.GetRawText());
            if (section.Count == 0) target.Remove(group);
            else if (section.Parent == null) target.Add(group, section);
        }
        if (target.Count == 0) draft.Remove("machineSettings");
        else if (target.Parent == null) draft.Add("machineSettings", target);
        return JsonSerializer.SerializeToElement(draft);
    }
}
