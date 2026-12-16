using System.ComponentModel;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "restore_swiss_archive_settings", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Вернуть из .mma в отдельную копию XML Swiss после «Сохранить как» в MM19 пропущенные управление, тормоз, прирост и адреса осей. Сопоставление по MechanismGuid. Правки XML имеют приоритет. Оболочки CH перестраиваются из сохранённых OSD.")]
    public static Task<string> RestoreSwissArchiveSettings(string archivePath, string archiveSha256,
        string editedPath, string editedSha256, bool createArchive = false, CancellationToken cancellationToken = default)
        => Run(cancellationToken, async () =>
        {
            var project = await AssemblyArchive.Load(archivePath, cancellationToken);
            var bytes = await Snapshot(editedPath, editedSha256?.ToLowerInvariant(), cancellationToken, ".xml", limit: LinksXmlLimit);
            if (SchemeDigest.Inspect(bytes).Status is "invalid" or "mismatch")
                throw new McpException("MMA_SWISS_EDITED_HASH");
            var document = LoadDraftXml(bytes);
            if (document.Root?.Name != "SCCollection" ||
                document.Root.Elements("SCType").Where(e => e.Element("Schema") != null).Take(2).ToArray() is not [var machine])
                throw new McpException("MMA_SWISS_LAYOUT");
            var schema = EditorTransferChild(machine, "Schema", required: true)!;
            if (TemplateXmlType(machine) != "SwissLathe2ChannelTemplate" ||
                EditorTransferValue(schema, "MechanismType") != "SwissType2FBMachine" ||
                !Guid.TryParse(EditorTransferValue(schema, "MechanismGuid"), out var guid) || guid == Guid.Empty)
                throw new McpException("MMA_SWISS_IDENTITY");
            var state = EditorTransferChild(machine, "MachineStateParameters", required: true)!;
            var restored = new List<string>();
            var kept = new List<string>();
            var settings = project.SwissSettings(archiveSha256, guid);
            foreach (var (axis, values) in settings.Axes)
            {
                var target = EditorTransferChild(state, axis, required: true)!;
                foreach (var (key, value) in values)
                    Supply(target, axis, key, value);
            }
            if (settings.Using is { } mode)
            {
                var change = EditorTransferChild(machine, "ToolChange");
                if (change == null) machine.Add(change = new XElement("ToolChange"));
                Supply(change, "ToolChange", "Using", mode);
            }
            void Supply(XElement parent, string path, string key, string value)
            {
                if (EditorTransferChild(parent, key) is { } existing)
                {
                    if ((string?)existing.Attribute("DefaultValue") != value) kept.Add(path + "." + key);
                    return;
                }
                parent.Add(KinematicSettings.Value(key, value));
                restored.Add(path + "." + key);
            }

            // Save As can rename the OSD without renaming the CH, and omit some CH links.
            // Recompute hulls from the actual edited geometry, never infer them from a filename.
            var assets = await ReadDraftAssets(document, editedPath, cancellationToken, rebuildCh: true);
            document.Descendants("ImageFile").Attributes("CHFileName").Remove();
            var id = Guid.NewGuid();
            var (plan, definition) = PrepareLocalEditorPlan(document, assets, editedPath, id, editorReady: true);
            var draft = await WriteKinematicDraft(definition, true, createArchive, 2, true, 1, cancellationToken, prepared: (id, plan));
            return new { status = "restored", mechanismGuid = guid, restored, keptEditorValues = kept, rebuiltCh = true, draft };
        });
}

internal sealed partial class AssemblyArchive
{
    internal (Dictionary<string, Dictionary<string, string>> Axes, string? Using) SwissSettings(string sha, Guid guid)
    {
        if (!digest.Equals(sha, StringComparison.OrdinalIgnoreCase)) throw Error("DIGEST_MISMATCH");
        var ids = Objects(xml.Root!);
        var parts = Child(xml.Root, "Mechanisms")!.Elements().Select(e => Resolve(e, ids)).ToArray();
        if (parts.Where(p => TypeName(p) == "SwissType2FBMachine" &&
                Guid.TryParse(Child(p, "GUID")?.Value, out var value) && value == guid).ToArray() is not [var swiss])
            throw Error("SWISS_IDENTITY");
        var result = new Dictionary<string, Dictionary<string, string>>();
        foreach (var role in new[] { "X1", "Y1", "Z1", "C1", "X2", "Y2", "Z2", "C2", "B" })
        {
            var part = Resolve(Child(swiss, role), ids);
            if (Child(part, "AxisParameters") is not { } entry) continue;
            var axis = Resolve(entry, ids);
            if ((bool?)axis.Attribute(Instance + "nil") == true) continue;
            var values = new Dictionary<string, string>();
            var address = Child(axis, "Address")?.Value;
            if (address != role)
            {
                if ((role, address) is not (("X1", "Y1") or ("Y1", "X1"))) throw Error("SWISS_ADDRESS");
                values.Add("Address", address);
            }
            if (Child(axis, "Control")?.Value is { } control && control != "Continues")
                values.Add("AxisControl", control is "Manual" or "Indexed" ? control : throw Error("SWISS_CONTROL"));
            if (Child(axis, "HasBrake") is { } brake && (bool)brake) values.Add("HasBrake", "True");
            if (Child(axis, "Increment") is { } step && (double)step != .001)
            {
                double increment = (double)step;
                if (increment <= 0 || !float.IsFinite((float)increment)) throw Error("SWISS_INCREMENT");
                values.Add("Incr", System.Xml.XmlConvert.ToString(increment));
            }
            if (values.Count != 0) result.Add("Axis" + role + "Pos", values);
        }
        return (result, CopySource(Array.IndexOf(parts, swiss))?.ToolChangeMode);
    }
}
