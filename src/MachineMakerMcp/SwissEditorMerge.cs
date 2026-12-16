using System.ComponentModel;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "merge_swiss_editor_project", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Свести правки осей из штатных Swiss-файлов MM19 в отдельную полную модель. " +
        "Проверяет привязку B к B1/B2, конфликт правок общих осей, сохранность каналов, OSD и CH. " +
        "Изменения структуры, геометрии, центров и гнёзд из редактора не переносятся.")]
    public static Task<string> MergeSwissEditorProject(
        [Description("Путь к swiss.mm.json из create_swiss_editor_project.")] string projectPath,
        [Description("SHA-256 проекта.")] string projectSha256,
        [Description("Один или два объекта {path,sha256} для сохранённых в MM19 XML. Адрес определяется по GUID.")] JsonElement edits,
        [Description("Создать ZIP общей модели.")] bool createArchive = false,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        if (edits.ValueKind != JsonValueKind.Array || edits.GetArrayLength() is < 1 or > 2)
            throw SwissProjectError("EDITS");
        var data = await Snapshot(projectPath, projectSha256?.ToLowerInvariant(), cancellationToken, ".json", limit: 1024 * 1024);
        SwissEditorProject? project;
        try { project = JsonSerializer.Deserialize<SwissEditorProject>(data, JsonSerializerOptions.Web); }
        catch (JsonException) { throw SwissProjectError("MANIFEST"); }
        if (project is not { Schema: SwissProjectSchema, Pages.Count: 1 or 2, Assets: not null } ||
            project.Master == Guid.Empty || project.Pages.Values.Contains(Guid.Empty) ||
            project.Pages.Values.Distinct().Count() != project.Pages.Count ||
            !project.Pages.Keys.ToHashSet().SetEquals(project.Pages.Count == 1 ? ["B"] : new[] { "B1", "B2" }))
            throw SwissProjectError("MANIFEST");
        string path = Path.Combine(Path.GetDirectoryName(projectPath)!, $"MM_{project.Master:N}.xml");
        var original = await Snapshot(path, project.MasterSha256, cancellationToken, ".xml", limit: LinksXmlLimit);
        if (SchemeDigest.Inspect(original).Status != "match") throw SwissProjectError("MASTER_HASH");
        var doc = LoadDraftXml(original);
        var master = EditorTransferMachine(doc);
        if (!Guid.TryParse(EditorTransferValue(master, "GUID"), out var guid) || guid != project.Master ||
            EditorTransferValue(master, "Group") != "LatheMilling" || master.Element("SubMachinesList") == null)
            throw SwissProjectError("MASTER_IDENTITY");
        var changes = new Dictionary<string, Dictionary<string, object>>();
        var seen = new HashSet<Guid>();
        var diagnostics = new List<object>();
        foreach (var edit in edits.EnumerateArray())
        {
            var fields = KinematicTree.Fields(edit, "edit", "path", "sha256");
            var bytes = await Snapshot(KinematicTree.ReadText(fields["path"], "edit.path"),
                KinematicTree.ReadText(fields["sha256"], "edit.sha256").ToLowerInvariant(), cancellationToken,
                ".xml", limit: LinksXmlLimit);
            var digest = SchemeDigest.Inspect(bytes);
            if (digest.Status is "invalid" or "mismatch") throw SwissProjectError("EDITED_HASH");
            var edited = LoadDraftXml(bytes);
            if (edited.Root?.Name != "SCCollection" ||
                edited.Root.Elements("SCType").Where(e => e.Element("Schema") != null).Take(2).ToArray() is not [var page] ||
                TemplateXmlType(page) != "SwissLathe2ChannelTemplate" ||
                !Guid.TryParse(EditorTransferValue(page, "GUID"), out var pageId) ||
                !project.Pages.ContainsValue(pageId) || !seen.Add(pageId))
                throw SwissProjectError("PAGE_IDENTITY");
            string tilt = project.Pages.Single(p => p.Value == pageId).Key;
            var schema = EditorTransferChild(page, "Schema", required: true)!;
            // SaveSwiss2FBMachine regenerates MechanismGuid. Only the machine GUID
            // survives the editor and uniquely binds a page to its project.
            if (EditorTransferValue(schema, "MechanismType") != "SwissType2FBMachine" ||
                !Guid.TryParse(EditorTransferValue(schema, "MechanismGuid"), out var mechanism) || mechanism == Guid.Empty)
                throw SwissProjectError("MECHANISM_IDENTITY");
            var x1 = EditorTransferChild(EditorTransferChild(schema, "AxisY1", true)!, "AxisX1", true)!;
            _ = EditorTransferChild(x1, "AxisB", true);
            if (mechanism != pageId) diagnostics.Add(new { code = "MM19_REBUILT_MECHANISM", address = tilt });
            var b = EditorTransferChild(EditorTransferChild(page, "MachineDimensions", true)!, "BAxis", true)!;
            if (!bool.TryParse(EditorTransferValue(b, "Enabled"), out bool enabled) || !enabled)
                throw SwissProjectError("B_DISABLED");
            var state = EditorTransferChild(page, "MachineStateParameters", true)!;
            foreach (string role in SharedSwissAxes.Append("B"))
            {
                string address = role == "B" ? tilt : role;
                var source = EditorTransferAxis(master, address);
                string id = KinematicCollisions.Id(source);
                var editedAxis = EditorTransferChild(state, "Axis" + role + "Pos", required: true)!;
                if (EditorTransferValue(editedAxis, "Address") is { } renamed && renamed != role)
                    throw SwissProjectError("RENAMED: " + role);
                foreach (var (key, property, kind) in EditorTransferFields)
                {
                    if (key is "priority" or "order") continue;
                    string? old = EditorTransferValue(source, property) ?? key switch
                    {
                        "control" => "Continues", "hasBrake" => "False", _ => null
                    };
                    string? value = EditorTransferValue(editedAxis, property);
                    if (old == null || value == null)
                    {
                        if (old != value && !(value == null && (key == "control" && old == "Continues" ||
                            key == "hasBrake" && old == "False")))
                            diagnostics.Add(new { code = "FIELD_NOT_EXPLICIT", address, field = property });
                        continue;
                    }
                    var previous = EditorTransferScalar(old, kind, property);
                    // The Swiss writer uses the OS decimal separator. NumberStyles.Float
                    // rejects thousands separators and multiple decimal points.
                    var current = EditorTransferScalar(kind is "number" or "positive" ? value.Replace(',', '.') : value,
                        kind, property);
                    // The editor can round a double to its single-precision representation on save.
                    if (Equals(previous, current) || previous is double a && current is double c && (float)a == (float)c)
                        continue;
                    if (!changes.TryGetValue(id, out var change))
                        changes.Add(id, change = new Dictionary<string, object> { ["id"] = id });
                    if (change.TryGetValue(key, out var existing) && !Equals(existing, current))
                        throw SwissProjectError("CONFLICT: " + address + "." + key);
                    change[key] = current;
                }
            }
        }

        // Do not load any geometry from the editor pages. All source asset paths
        // are relative to the pinned master, and their hashes must still agree.
        var assets = await ReadDraftAssets(doc, path, cancellationToken, project.Assets);
        var definition = new Dictionary<string, object>
        {
            ["name"] = EditorTransferValue(master, "Name") ?? "Swiss",
            ["template"] = new { path, sha256 = project.MasterSha256 },
            ["axes"] = changes.Values, ["images"] = assets.Images
        };
        if (assets.Hulls.Count > 0) definition["hulls"] = assets.Hulls;
        var input = JsonSerializer.SerializeToElement(definition, JsonSerializerOptions.Web);
        var check = await PrepareKinematics(input, "Preview", Guid.NewGuid(), false, cancellationToken, true);
        var after = EditorTransferMachine(check.Doc);
        if (EditorTransferValue(after, "Group") != "LatheMilling" ||
            !XNode.DeepEquals(master.Element("SubMachinesList"), after.Element("SubMachinesList")))
            throw SwissProjectError("SUBMACHINES");
        var result = await WriteKinematicDraft(input, false, createArchive, 1, true, 1, cancellationToken);
        return new
        {
            schema = "mm.swiss-editor-merge/1", status = changes.Count == 0 ? "no_changes" : "merged",
            axes = changes.Values, diagnostics, submachinesPreserved = true, editedGeometryInspected = false,
            scope = "axisSettings", draft = result, editorVerified = false, camVerified = false
        };
    });
}
