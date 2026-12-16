using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private const string LinkedEditorSchema = "mm.linked-editor/1";
    private const int LinkedProjectLimit = 1024 * 1024;
    private const string LinkedEditorBaseline = "source.xml";
    private sealed record LinkedEditorProject(string Schema, string OriginalSha256,
        Dictionary<string, string> Assets);

    [McpServerTool(Name = "prepare_linked_editor_roundtrip", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Закрепить исходный XML с linkedBranchCopies или bindValue и его OSD/CH перед редактированием копии в MM19. Возвращает проект и аргументы восстановления.")]
    public static Task<string> PrepareLinkedEditorRoundtrip(
        [Description("Абсолютный путь исходного MCP XML. Проект сохранит отдельный снимок XML.")] string path,
        [Description("SHA-256 исходного XML.")] string sourceSha256,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        var bytes = await Snapshot(path, sourceSha256?.ToLowerInvariant(), cancellationToken, ".xml", limit: LinksXmlLimit);
        if (SchemeDigest.Inspect(bytes).Status != "match") throw LinkedEditorError("ORIGINAL_HASH");
        var original = LoadDraftXml(bytes);
        var assets = await ReadDraftAssets(original, path, cancellationToken);
        var pins = assets.Images.Values.Concat(assets.Hulls.Values)
            .Select(asset => JsonSerializer.SerializeToElement(asset, JsonSerializerOptions.Web))
            .ToDictionary(asset => Path.GetRelativePath(Path.GetDirectoryName(path)!, asset.GetProperty("path").GetString()!)
                .Replace('\\', '/'), asset => asset.GetProperty("sha256").GetString()!, StringComparer.Ordinal);
        var check = new XDocument(original);
        RestoreLinkedEditorMetadata(original, check);
        var id = Guid.NewGuid();
        _ = PrepareLocalEditorPlan(check, assets, path, id, editorReady: true);
        return WriteLinkedEditorProject(path, bytes, Hash(bytes), pins).Project;
    });

    private static (object Project, StepImageDirectory Directory) WriteLinkedEditorProject(
        string path, byte[] bytes, string sha256, Dictionary<string, string> pins)
    {
        var project = new LinkedEditorProject(LinkedEditorSchema, sha256, pins);
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(project, JsonSerializerOptions.Web);
        if (manifest.Length > LinkedProjectLimit) throw LinkedEditorError("PROJECT_LIMIT");
        var dir = StepImageDirectory.CreateKinematicDraft();
        const string filename = "linked.mm.json";
        string projectPath = Path.Combine(dir.Path, filename);
        string projectSha256 = Hash(manifest);
        try
        {
            dir.Write(LinkedEditorBaseline, bytes, project.OriginalSha256);
            dir.Write(filename, manifest, projectSha256);
        }
        catch { dir.Cleanup(); throw; }
        return (new { schema = LinkedEditorSchema, editorInput = path, projectPath, projectSha256,
            restoreArguments = new { projectPath, projectSha256 } }, dir);
    }

    private static bool HasLinkedEditorMetadata(XDocument doc) =>
        doc.Root?.Elements("SCType").SingleOrDefault(e => e.Element("Schema") != null)?.Element("Schema") is { } schema &&
        TemplateChanges.LinkedEditorComments(schema).Length != 0;

    [McpServerTool(Name = "restore_linked_editor_roundtrip", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Вернуть связи и формулы после сохранения копии в MM19. Проверяет конфликт в вычисляемом поле, копии или её параметре. Выпускает отдельный комплект с пересчитанными значениями.")]
    public static Task<string> RestoreLinkedEditorRoundtrip(
        [Description("Абсолютный путь к linked.mm.json.")] string projectPath,
        [Description("SHA-256 проекта.")] string projectSha256,
        [Description("Абсолютный путь к XML, сохранённому редактором.")] string editedPath,
        [Description("SHA-256 XML, сохранённого редактором.")] string editedSha256,
        [Description("Также создать ZIP восстановленного комплекта.")] bool createArchive = false,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        var data = await Snapshot(projectPath, projectSha256?.ToLowerInvariant(), cancellationToken, ".json", limit: LinkedProjectLimit);
        LinkedEditorProject? project;
        try { project = JsonSerializer.Deserialize<LinkedEditorProject>(data, JsonSerializerOptions.Web); }
        catch (JsonException) { throw LinkedEditorError("PROJECT"); }
        if (project is not { Schema: LinkedEditorSchema, Assets: not null }) throw LinkedEditorError("PROJECT");
        var baselinePath = Path.Combine(Path.GetDirectoryName(projectPath)!, LinkedEditorBaseline);
        var source = await Snapshot(baselinePath, project.OriginalSha256, cancellationToken, ".xml", limit: LinksXmlLimit);
        var edited = await Snapshot(editedPath, editedSha256?.ToLowerInvariant(), cancellationToken, ".xml", limit: LinksXmlLimit);
        if (SchemeDigest.Inspect(source).Status != "match") throw LinkedEditorError("ORIGINAL_HASH");
        if (SchemeDigest.Inspect(edited).Status is "invalid" or "mismatch") throw LinkedEditorError("EDITED_HASH");
        var editedDoc = LoadDraftXml(edited);
        var assets = await ReadDraftAssets(editedDoc, editedPath, cancellationToken, project.Assets);
        RestoreLinkedEditorMetadata(LoadDraftXml(source), editedDoc);
        var guid = Guid.NewGuid();
        var (plan, definition) = PrepareLocalEditorPlan(editedDoc, assets, editedPath, guid, editorReady: true);
        var draft = await WriteKinematicDraft(definition, false, createArchive,
            1, true, 1, cancellationToken, prepared: (guid, plan));
        return new { schema = LinkedEditorSchema, status = "restored", draft, editorVerified = false };
    });

    private static (KinematicPlan Plan, JsonElement Definition) PrepareLocalEditorPlan(
        XDocument doc, DraftAssets assets, string path, Guid guid, bool editorReady)
    {
        var input = new Dictionary<string, object>
        {
            ["name"] = EditorTransferValue(assets.Machine, "Name") ?? "Machine",
            ["images"] = assets.Images,
            ["template"] = new { path }
        };
        if (assets.Hulls.Count > 0) input["hulls"] = assets.Hulls;
        var definition = JsonSerializer.SerializeToElement(input, JsonSerializerOptions.Web);
        var fields = KinematicTree.Fields(definition, "definition", "name", "template", "images", "hulls", "axes", "edits",
            "collisionPairs", "machineDimensions", "holders", "submachines", "toolChange", "floorCS", "assembly",
            "leads", "drawingDimensions", "visual", "latheConnectors", "equipmentSelections", "machineSettings");
        var plan = PrepareTemplate(doc, fields, definition, "MM_" + guid.ToString("N"), guid, false,
            Path.GetDirectoryName(path)!, editorReady, framesOnly: false);
        return (plan, definition);
    }

    internal static void RestoreLinkedEditorMetadata(XDocument original, XDocument edited)
    {
        var machine = LinkedEditorMachine(original);
        var target = LinkedEditorMachine(edited);
        if (TemplateXmlType(machine) != TemplateXmlType(target)) throw LinkedEditorError("IDENTITY");
        var schema = EditorTransferChild(machine, "Schema", required: true)!;
        var targetSchema = EditorTransferChild(target, "Schema", required: true)!;
        CheckGuid(machine, target, "GUID");
        CheckGuid(schema, targetSchema, "MechanismGuid");
        var originalMetadata = TemplateChanges.LinkedEditorComments(schema);
        if (originalMetadata.Length == 0) throw LinkedEditorError("NO_METADATA");
        var editedMetadata = TemplateChanges.LinkedEditorComments(targetSchema);
        if (editedMetadata.GroupBy(c => c.Value).Any(g => g.Count() != 1) ||
            editedMetadata.Any(c => !originalMetadata.Any(o => o.Value == c.Value)))
            throw LinkedEditorError("METADATA_CONFLICT");
        var source = new TemplateChanges(machine, schema, EditorTransferChild(machine, "MachineStateParameters", true)!, Guid.Empty);
        var destination = new TemplateChanges(target, targetSchema, EditorTransferChild(target, "MachineStateParameters", true)!, Guid.Empty);
        var formula = TemplateChanges.LinkedEditorFormulaComment(schema);
        source.RestoreValueBindings();
        source.VerifyEditorBindings(destination);
        var branches = source.RestoreBranchRecipes(destination);
        editedMetadata.Remove();
        targetSchema.Add(branches, formula);
    }

    private static XElement LinkedEditorMachine(XDocument doc) =>
        doc.Root?.Name == "SCCollection" &&
        doc.Root.Elements("SCType").Where(e => e.Element("Schema") != null).Take(2).ToArray() is [var machine]
            ? machine : throw LinkedEditorError("LAYOUT");

    private static bool SameLinkedEditorElement(XElement before, XElement after)
    {
        if (before.Name != after.Name || before.Attributes().Count() != after.Attributes().Count() ||
            before.Attributes().Any(a => !SameAttribute(a, after.Attribute(a.Name)))) return false;
        return Content(before).SequenceEqual(Content(after), LinkedEditorNodeEquality.Instance);

        static IEnumerable<XNode> Content(XElement element) => element.Nodes().Where(n => n is not XComment &&
            !(element.HasElements && n is XText t && t is not XCData && string.IsNullOrWhiteSpace(t.Value)));

        bool SameAttribute(XAttribute attribute, XAttribute? candidate)
        {
            if (attribute.Value == candidate?.Value) return true;
            if (attribute.Name != "DefaultValue" || candidate == null ||
                TemplateScalarKind(before) is not ("number" or "integer")) return false;
            return decimal.TryParse(attribute.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var first) &&
                decimal.TryParse(candidate.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var second) &&
                first == second;
        }
    }

    private sealed class LinkedEditorNodeEquality : IEqualityComparer<XNode>
    {
        internal static readonly LinkedEditorNodeEquality Instance = new();
        public bool Equals(XNode? x, XNode? y) => x is XElement a && y is XElement b
            ? SameLinkedEditorElement(a, b) : XNode.DeepEquals(x, y);
        public int GetHashCode(XNode obj) => 0;
    }

    private sealed partial class TemplateChanges
    {
        internal static XComment[] LinkedEditorComments(XElement schema) => schema.Nodes().OfType<XComment>()
            .Where(c => c.Value.StartsWith(RecipePrefix, StringComparison.Ordinal) ||
                c.Value.StartsWith(FormulaPrefix, StringComparison.Ordinal)).ToArray();

        internal static XComment? LinkedEditorFormulaComment(XElement schema) => schema.Nodes().OfType<XComment>()
            .FirstOrDefault(c => c.Value.StartsWith(FormulaPrefix, StringComparison.Ordinal)) is { } formula
            ? new XComment(formula) : null;
    }

    private static McpException LinkedEditorError(string reason, string? detail = null) =>
        new("KINEMATIC_LINKED_EDITOR_" + reason + (detail == null ? "" : ": " + detail));
}
