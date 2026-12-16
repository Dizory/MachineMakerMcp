using System.ComponentModel;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private const string InterpreterProperty = "SNCIFile";
    private const string PlmProperty = "SPPPLMObject";
    private const string PostprocessorProperty = "SPPFile";
    private const string WcsProperty = "ControlData.LocalCS.RobotBaseAxisID";
    private const string WcsEnabledProperty = "ControlData.LocalCS.MoveWCSwithRobotBase";
    private const string FlipProperty = "ControlData.DefaultFlips.Flip5x";

    internal static bool HasPropertyEditorRoute(string path, IReadOnlyDictionary<string, string> metadata) =>
        path switch
        {
            InterpreterProperty => metadata.GetValueOrDefault("CustomDialogID") == "InterpreterFileDialog",
            PlmProperty => metadata.GetValueOrDefault("BtnPresenter") == "PPPLMSelector",
            WcsProperty or "ControlData.LocalCS.RobotBaseAxisSelector" =>
                metadata.GetValueOrDefault("EnumPresenter") == "RobotBaseAxisSelector",
            FlipProperty or "ControlData.DefaultFlips" => metadata.GetValueOrDefault("VisPresenter") == "TFlipsPresenter",
            _ => false
        };

    [McpServerTool(Name = "inspect_machine_property_editors", ReadOnly = true, Idempotent = true),
     Description("Проверить специализированные редакторы на закреплённом явном XML и перечислить допустимые оси WCS.")]
    public static Task<string> InspectMachinePropertyEditors(string path, string sourceSha256,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        var doc = await ReadPropertyEditorDocument(path, sourceSha256, cancellationToken);
        var machine = EditorTransferMachine(doc);
        string[] axes = PropertyEditorAxes(machine);
        return new
        {
            schema = "mm.property-editor/1", sourceSha256 = sourceSha256.ToLowerInvariant(),
            properties = new[]
            {
                Describe(InterpreterProperty, "InterpreterFileDialog", InterpreterProperty, true),
                Describe(PlmProperty, "PPPLMSelector", PostprocessorProperty, true),
                Describe(WcsProperty, "RobotBaseAxisSelector", WcsProperty,
                    axes.Length > 0 && !PropertyEditorLocked(machine, WcsEnabledProperty)),
                Describe(FlipProperty, "TFlipsPresenter", FlipProperty, SupportsPropertyFlip(machine))
            },
            wcsAxes = axes
        };

        object Describe(string property, string editor, string output, bool applicable)
        {
            var field = PropertyEditorField(machine, output);
            return new { path = property, editor, output, current = (string?)field?.Attribute("DefaultValue"),
                available = applicable && !PropertyEditorLocked(machine, output) };
        }
    });

    [McpServerTool(Name = "apply_machine_property_editors", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Записать значения специализированных редакторов в новый комплект явной схемы. properties использует массив {path,value}, где value содержит editor и аргументы выбранного редактора.")]
    public static Task<string> ApplyMachinePropertyEditors(string path, string sourceSha256, JsonElement properties,
        bool createArchive = false, CancellationToken cancellationToken = default) =>
        ApplyMachinePropertyEditorsCore(path, sourceSha256, properties, createArchive, PlmHttpCatalog.FromEnvironment,
            cancellationToken);

    internal static Task<string> ApplyMachinePropertyEditorsCore(string path, string sourceSha256, JsonElement properties,
        bool createArchive, Func<PlmHttpCatalog> createProvider, CancellationToken cancellationToken) =>
        Run(cancellationToken, async () =>
    {
        if (properties.ValueKind != JsonValueKind.Array || properties.GetArrayLength() is < 1 or > 4)
            throw PropertyEditorError("PROPERTIES");
        var doc = await ReadPropertyEditorDocument(path, sourceSha256, cancellationToken);
        var machine = EditorTransferMachine(doc);
        var changed = new HashSet<string>(StringComparer.Ordinal);
        PlmHttpCatalog.Artifact? remotePost = null;
        foreach (var request in properties.EnumerateArray())
        {
            var fields = KinematicTree.Fields(request, "properties", "path", "value");
            string property = KinematicTree.ReadText(fields["path"], "properties.path");
            var value = fields["value"];
            if (!changed.Add(property)) throw PropertyEditorError("DUPLICATE", property);
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("editor", out var editor))
                throw PropertyEditorError("EDITOR", property);
            switch (property, KinematicTree.ReadText(editor, "editor"))
            {
                case (InterpreterProperty, "InterpreterFileDialog"):
                    RequireEditorWritable(machine, InterpreterProperty);
                    var interpreter = KinematicTree.Fields(value, "value", "editor", "reference", "file");
                    string reference = await ReadPropertyEditorFile(interpreter["reference"], interpreter["file"],
                        "interpreter", cancellationToken);
                    ApplyFileSetting(machine, "interpreter", reference);
                    break;
                case (PlmProperty, "PPPLMSelector"):
                    RequireEditorWritable(machine, PostprocessorProperty);
                    if (value.TryGetProperty("remote", out _))
                    {
                        remotePost = await ResolveRemotePlm(value, createProvider, cancellationToken);
                        ApplyFileSetting(machine, "postprocessor", remotePost.Item.FileName);
                    }
                    else ApplyFileSetting(machine, "postprocessor", await ResolveLocalPlm(value, cancellationToken));
                    break;
                case (WcsProperty, "RobotBaseAxisSelector"):
                    RequireEditorWritable(machine, WcsProperty);
                    RequireEditorWritable(machine, WcsEnabledProperty);
                    var selector = KinematicTree.Fields(value, "value", "editor", "axis");
                    string axis = KinematicTree.ReadText(selector["axis"], "axis");
                    if (!PropertyEditorAxes(machine).Contains(axis, StringComparer.Ordinal))
                        throw PropertyEditorError("AXIS", axis);
                    KinematicMachineSettings.Apply(machine, JsonSerializer.SerializeToElement(new { robot = new { wcsAxis = axis } }));
                    break;
                case (FlipProperty, "TFlipsPresenter"):
                    RequireEditorWritable(machine, FlipProperty);
                    var flip = KinematicTree.Fields(value, "value", "editor", "enabled");
                    if (!SupportsPropertyFlip(machine) || flip["enabled"].ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw PropertyEditorError("FLIP", property);
                    PropertyEditorField(machine, FlipProperty)!.SetAttributeValue("DefaultValue", flip["enabled"].GetBoolean() ? "True" : "False");
                    break;
                default: throw PropertyEditorError("EDITOR", property);
            }
        }

        var assets = await ReadDraftAssets(doc, path, cancellationToken);
        var guid = Guid.NewGuid();
        var (plan, definition) = PrepareLocalEditorPlan(doc, assets, path, guid, editorReady: true);
        StepImageDirectory? destination = null;
        try
        {
            object? postprocessor = null;
            Dictionary<string, string>? archiveFiles = null;
            if (remotePost != null)
            {
                destination = StepImageDirectory.CreateKinematicDraft();
                postprocessor = SavePlmFile(destination, remotePost);
                archiveFiles = new Dictionary<string, string> { [remotePost.Item.FileName] = remotePost.Item.Sha256 };
            }
            var draft = await WriteKinematicDraft(definition, false, createArchive, 1, true, 1, cancellationToken,
                destination: destination, prepared: (guid, plan), additionalArchiveFiles: archiveFiles);
            return new { schema = "mm.property-editor/1", properties = changed, draft, postprocessor };
        }
        catch
        {
            destination?.Cleanup();
            throw;
        }
    });

    private static async Task<XDocument> ReadPropertyEditorDocument(string path, string sourceSha256, CancellationToken token)
    {
        var bytes = await Snapshot(path, sourceSha256?.ToLowerInvariant(), token, ".xml", limit: LinksXmlLimit);
        if (SchemeDigest.Inspect(bytes).Status is "invalid" or "mismatch")
            throw PropertyEditorError("SOURCE_HASH");
        return LoadDraftXml(bytes);
    }

    private static bool SupportsPropertyFlip(XElement machine)
    {
        var field = PropertyEditorField(machine, FlipProperty);
        return field != null && !field.HasElements && string.IsNullOrWhiteSpace(field.Value) &&
            TemplateXmlType(field) is (null or "Boolean" or "boolean" or "TMachineFlipType") &&
            ((string?)field.Attribute("DefaultValue") is not { } current || bool.TryParse(current, out _));
    }

    private static string[] PropertyEditorAxes(XElement machine)
    {
        if (!KinematicAssembly.IsRobot(machine) || machine.Element("Schema") is not { } schema) return [];
        return schema.Descendants().Where(IsBranchElement).Select(KinematicCollisions.Id)
            .Distinct(StringComparer.Ordinal).Where(id =>
            {
                try { return KinematicMachineSettings.LinearAxis(machine, id) == id; }
                catch (McpException) { return false; }
            }).ToArray();
    }

    private static XElement? PropertyEditorField(XElement machine, string path)
    {
        var field = machine;
        foreach (string part in path.Split('.'))
        {
            field = EditorTransferChild(field, part);
            if (field == null) return null;
        }
        return field;
    }

    private static bool PropertyEditorLocked(XElement machine, string path)
    {
        XElement? field = machine;
        foreach (string part in path.Split('.').Prepend(""))
        {
            if (part.Length != 0) field = EditorTransferChild(field, part);
            if (field == null) break;
            if (field.Attributes().Any(a =>
                a.Name.LocalName is ("ReadOnly" or "ViewOnly" or "Obsolete" or "IsStructural" or "AllowRedeclare") &&
                (!bool.TryParse(a.Value, out bool locked) || locked) ||
                a.Name.LocalName == "Enabled" && (!bool.TryParse(a.Value, out bool on) || !on) ||
                a.Name.LocalName == "DefaultValueExpression"))
                return true;
        }
        return false;
    }

    private static void RequireEditorWritable(XElement machine, string path)
    {
        if (PropertyEditorLocked(machine, path)) throw PropertyEditorError("READ_ONLY", path);
    }

    private static void ApplyFileSetting(XElement machine, string key, string reference) =>
        KinematicMachineSettings.Apply(machine, JsonSerializer.SerializeToElement(new
            { files = new Dictionary<string, string>(StringComparer.Ordinal) { [key] = reference } }));

    private static async Task<string> ReadPropertyEditorFile(JsonElement referenceField, JsonElement fileField,
        string kind, CancellationToken token)
    {
        string reference = KinematicTree.ReadText(referenceField, "reference");
        var file = KinematicTree.Fields(fileField, "file", "path", "sha256");
        string path = KinematicTree.ReadText(file["path"], "file.path");
        if (!KinematicMachineSettings.ValidReference(kind, reference) ||
            !Path.GetFileName(reference).Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))
            throw PropertyEditorError("FILE_REFERENCE");
        string sha256 = KinematicTree.ReadText(file["sha256"], "file.sha256").ToLowerInvariant();
        await Snapshot(path, sha256, token, Path.GetExtension(reference), limit: 32 * 1024 * 1024);
        return reference;
    }

    private static async Task<string> ResolveLocalPlm(JsonElement value, CancellationToken token)
    {
        var fields = KinematicTree.Fields(value, "value", "editor", "catalog", "id");
        var catalog = KinematicTree.Fields(fields["catalog"], "catalog", "path", "sha256");
        var bytes = await Snapshot(KinematicTree.ReadText(catalog["path"], "catalog.path"),
            KinematicTree.ReadText(catalog["sha256"], "catalog.sha256").ToLowerInvariant(), token,
            ".json", limit: 1024 * 1024);
        JsonDocument parsed;
        try { parsed = JsonDocument.Parse(bytes); }
        catch (JsonException) { throw PropertyEditorError("CATALOG"); }
        using var doc = parsed;
        var data = KinematicTree.Fields(doc.RootElement, "catalog", "schema", "items");
        if (KinematicTree.ReadText(data["schema"], "catalog.schema") != "mm.local-plm/1" ||
            data["items"].ValueKind != JsonValueKind.Array || data["items"].GetArrayLength() is < 1 or > 1024)
            throw PropertyEditorError("CATALOG");
        string id = KinematicTree.ReadText(fields["id"], "id");
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, JsonElement>? selected = null;
        foreach (var item in data["items"].EnumerateArray())
        {
            var entry = KinematicTree.Fields(item, "catalog.item", "id", "reference", "file");
            string key = KinematicTree.ReadText(entry["id"], "catalog.item.id");
            if (!known.Add(key)) throw PropertyEditorError("CATALOG_DUPLICATE", key);
            if (key == id) selected = entry;
        }
        if (selected == null) throw PropertyEditorError("CATALOG_ENTRY", id);
        return await ReadPropertyEditorFile(selected["reference"], selected["file"], "postprocessor", token);
    }

    private static McpException PropertyEditorError(string reason, string? detail = null) =>
        new("KINEMATIC_PROPERTY_EDITOR_" + reason + (detail == null ? "" : ": " + detail));
}
