using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "transfer_editor_axis_edits", ReadOnly = true, Idempotent = true),
     Description("Подготовить повторную сборку исходного комплекта с изменёнными скалярными настройками выбранных осей из копии MM19. " +
        "Совпадение проверяется по GUID станка и механизма, ID параметра и пути узла. Возвращает draftArguments для create_kinematic_draft.")]
    public static async Task<string> TransferEditorAxisEdits(
        [Description("Локальная исходная схема XML.")] string originalPath,
        [Description("SHA-256 исходной схемы.")] string originalSha256,
        [Description("Локальная копия XML после сохранения в MM19.")] string editedPath,
        [Description("SHA-256 копии MM19.")] string editedSha256,
        [Description("Адреса выбранных осей в исходной схеме, например [\"B2\"].")] string[] addresses,
        CancellationToken cancellationToken = default)
    {
        if (addresses is not { Length: > 0 and <= 64 } ||
            addresses.Any(a => a == null || a.Length > 64 || !IsAxisAddress(a)) ||
            addresses.Distinct(StringComparer.OrdinalIgnoreCase).Count() != addresses.Length)
            throw EditorTransferError("ADDRESSES");

        var reopened = JsonNode.Parse(await ReopenKinematicDraft(originalPath, originalSha256, cancellationToken))!;
        return await Run(cancellationToken, async () =>
        {
            var original = await Snapshot(originalPath, originalSha256?.ToLowerInvariant(), cancellationToken,
                ".xml", limit: LinksXmlLimit);
            var edited = await Snapshot(editedPath, editedSha256?.ToLowerInvariant(), cancellationToken,
                ".xml", limit: LinksXmlLimit);
            var digest = SchemeDigest.Inspect(edited);
            if (digest.Status is "invalid" or "mismatch")
                throw EditorTransferError("EDITED_CONTENT_HASH");
            var transfer = BuildEditorAxisTransfer(LoadDraftXml(original), LoadDraftXml(edited), addresses);
            var arguments = reopened["draftArguments"]!;
            if (transfer.Axes.Count != 0)
            {
                var definition = arguments["definition"]!;
                definition["axes"] = JsonSerializer.SerializeToNode(transfer.Axes, JsonSerializerOptions.Web);
                var guid = Guid.NewGuid();
                await PrepareKinematics(JsonSerializer.SerializeToElement(definition, JsonSerializerOptions.Web),
                    "MM_" + guid.ToString("N"), guid, false, cancellationToken, editorReady: true);
            }
            return new
            {
                schema = "mm.editor-axis-transfer/1",
                status = transfer.Axes.Count == 0 ? "no_changes" : "ready",
                editedSchemeContentHash = digest, transfer.Axes, transfer.Diagnostics, draftArguments = arguments,
                editedGeometryInspected = false
            };
        });
    }

    internal sealed record EditorAxisTransfer(List<Dictionary<string, object>> Axes, List<object> Diagnostics);

    internal static EditorAxisTransfer BuildEditorAxisTransfer(XDocument original, XDocument edited, string[] addresses,
        bool includeSelectedSettings = false)
    {
        var before = EditorTransferMachine(original);
        var after = EditorTransferMachine(edited);
        var beforeSchema = EditorTransferChild(before, "Schema", required: true)!;
        var afterSchema = EditorTransferChild(after, "Schema", required: true)!;
        CheckGuid(before, after, "GUID");
        CheckGuid(beforeSchema, afterSchema, "MechanismGuid");

        var issues = new List<object>();
        var changes = new List<Dictionary<string, object>>();
        var beforeGroup = EditorTransferValue(before, "Group");
        var afterGroup = EditorTransferValue(after, "Group");
        if (beforeGroup != afterGroup)
            issues.Add(new { code = "EDITOR_GROUP_CHANGED", original = beforeGroup, edited = afterGroup });
        var beforeSubmachines = EditorTransferChild(before, "SubMachinesList");
        var afterSubmachines = EditorTransferChild(after, "SubMachinesList");
        if (!SameEditorTree(beforeSubmachines, afterSubmachines))
            issues.Add(new
            {
                code = afterSubmachines?.HasElements == true ? "EDITOR_SUBMACHINES_CHANGED" : "EDITOR_SUBMACHINES_LOST",
                original = beforeSubmachines?.Elements().Select(KinematicCollisions.Id).ToArray() ?? [],
                edited = afterSubmachines?.Elements().Select(KinematicCollisions.Id).ToArray() ?? []
            });
        if (!SameEditorTree(beforeSchema, afterSchema))
            issues.Add(new { code = "EDITOR_SCHEMA_DIFFERENCES_IGNORED" });
        issues.Add(new { code = includeSelectedSettings ? "EDITOR_ONLY_SELECTED_FIELDS_TRANSFERRED" :
            "EDITOR_POSES_GEOMETRY_AND_OTHER_SETTINGS_NOT_TRANSFERRED" });

        foreach (var address in addresses)
        {
            var sourceAxis = EditorTransferAxis(before, address);
            var editedAxis = EditorTransferAxis(after, address);
            string id = KinematicCollisions.Id(sourceAxis);
            if (id != KinematicCollisions.Id(editedAxis) ||
                EditorTransferAxisNode(beforeSchema, sourceAxis, id) != EditorTransferAxisNode(afterSchema, editedAxis, id))
                throw EditorTransferError("AXIS_IDENTITY: " + address);
            var values = new Dictionary<string, object> { ["id"] = id };
            foreach (var (key, property, kind) in EditorTransferFields)
            {
                string? old = EditorTransferValue(sourceAxis, property);
                string? current = EditorTransferValue(editedAxis, property);
                if (old == current) continue;
                if (old == null || current == null)
                {
                    issues.Add(new { code = "EDITOR_AXIS_FIELD_NOT_EXPLICIT_IN_BOTH", address, field = property });
                    continue;
                }
                var previous = EditorTransferScalar(old, kind, property);
                var incoming = EditorTransferScalar(current, kind, property);
                if (!Equals(previous, incoming)) values.Add(key, incoming);
            }
            if (values.Count > 1) changes.Add(values);
        }
        return new(changes, issues);
    }

    private static readonly (string Key, string Property, string Kind)[] EditorTransferFields =
    [
        ("min", "Min", "number"), ("max", "Max", "number"), ("home", "InitialValue", "number"),
        ("control", "AxisControl", "control"), ("increment", "Incr", "positive"),
        ("hasBrake", "HasBrake", "boolean"), ("priority", "Priority", "integer"), ("order", "Order", "integer")
    ];

    private static XElement EditorTransferMachine(XDocument doc) =>
        doc.Root?.Name == "SCCollection" &&
        doc.Root.Elements("SCType").Where(e => e.Element("Schema") != null).Take(2).ToArray() is [var machine] &&
        TemplateXmlType(machine) == "AbstractMachine"
            ? machine : throw EditorTransferError("LAYOUT");

    private static void CheckGuid(XElement before, XElement after, string id)
    {
        if (!Guid.TryParse(EditorTransferValue(before, id), out var first) || first == Guid.Empty ||
            !Guid.TryParse(EditorTransferValue(after, id), out var second) || first != second)
            throw EditorTransferError("IDENTITY: " + id);
    }

    private static XElement EditorTransferAxis(XElement machine, string address)
    {
        var state = EditorTransferChild(machine, "MachineStateParameters", required: true)!;
        var axes = state.Elements().Where(IsTemplateAxis).Where(e =>
            string.Equals(EditorTransferValue(e, "Address"), address, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (axes is not [var axis] || string.IsNullOrEmpty(KinematicCollisions.Id(axis)) ||
            EditorTransferChild(state, KinematicCollisions.Id(axis), required: true) != axis)
            throw EditorTransferError("AXIS: " + address);
        return axis;
    }

    private static (string Path, string Kind, string? Group, double Channel, double Scale, double X, double Y, double Z)
        EditorTransferAxisNode(XElement schema, XElement parameter, string id)
    {
        var targets = schema.Descendants("SCType")
            .Where(e => e.Elements().Any(p => KinematicCollisions.Id(p) == "ParameterName") &&
                string.Equals(EditorTransferValue(e, "ParameterName"), id, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (targets is not [var node] || EditorTransferValue(node, "ParameterName") != id ||
            TemplateXmlType(node) is not ("TMachineAxis" or "TToolAxisX" or "TToolAxisY" or "TToolAxisZ"))
            throw EditorTransferError("AXIS_NODE: " + id);

        // MM19 substitutes TToolAxisX/Y/Z + TAxisX/Y/ZPosition for standard linear slides.
        // Match their effective semantics, not just the spelling of the serialized type.
        var nodeType = TemplateXmlType(node)!;
        bool specialized = nodeType != "TMachineAxis";
        var kind = EditorTransferValue(node, "AxisType") ?? (specialized ? "Linear" : null);
        string? group = EditorTransferValue(parameter, "Group");
        var parameterType = TemplateXmlType(parameter);
        if (parameterType is "TAxisXPosition" or "TAxisYPosition" or "TAxisZPosition")
        {
            if (!specialized || parameterType[5] != nodeType[^1]) throw EditorTransferError("AXIS_PROFILE: " + id);
            group ??= "LinearAxis";
        }
        else if (parameterType != "TMachineStateParameter") throw EditorTransferError("AXIS_PROFILE: " + id);
        if (kind is not ("Linear" or "Rotary") || specialized && kind != "Linear")
            throw EditorTransferError("AXIS_NODE: " + id);
        double Scalar(XElement element, string property, double defaultValue) =>
            EditorTransferValue(element, property) is string s
                ? (double)EditorTransferScalar(s, "number", property) : defaultValue;
        double[] direction = [0,0,0];
        if (kind == "Linear")
        {
            if (EditorTransferChild(node, "Direction") is { } vector)
                direction = [Scalar(vector, "X", 0), Scalar(vector, "Y", 0), Scalar(vector, "Z", 0)];
            else if (specialized) direction[nodeType[^1] - 'X'] = 1;
            else throw EditorTransferError("AXIS_DIRECTION: " + id);
        }
        var path = node.AncestorsAndSelf().TakeWhile(e => e != schema).Reverse().ToArray();
        foreach (var entry in path)
            if (EditorTransferChild(entry.Parent!, KinematicCollisions.Id(entry), required: true) != entry ||
                string.IsNullOrEmpty(KinematicCollisions.Id(entry)) || KinematicCollisions.Id(entry).Contains('/'))
                throw EditorTransferError("AXIS_PATH: " + id);
        return (string.Join('/', path.Select(KinematicCollisions.Id)), kind, group,
            Scalar(node, "Channel", 1), Scalar(node, "Scale", 1), direction[0], direction[1], direction[2]);
    }

    private static XElement? EditorTransferChild(XElement parent, string id, bool required = false)
    {
        var matches = parent.Elements().Where(e => string.Equals(KinematicCollisions.Id(e), id,
            StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches is [var child] && KinematicCollisions.Id(child) == id) return child;
        if (matches.Length != 0 || required) throw EditorTransferError("AMBIGUOUS_OR_MISSING: " + id);
        return null;
    }

    private static string? EditorTransferValue(XElement parent, string id)
    {
        var child = EditorTransferChild(parent, id);
        if (child == null) return null;
        if (child.HasElements || !string.IsNullOrWhiteSpace(child.Value) ||
            child.Attributes().Any(a => a.Name.LocalName == "DefaultValueExpression") ||
            child.Attribute("DefaultValue") is not { } value || value.Value.Contains('['))
            throw EditorTransferError("EXPLICIT_VALUE: " + id);
        return value.Value;
    }

    private static object EditorTransferScalar(string value, string kind, string field) => kind switch
    {
        "number" or "positive" when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture,
            out var number) && float.IsFinite((float)number) && (kind != "positive" || (float)number > 0) => number,
        "boolean" when bool.TryParse(value, out var boolean) => boolean,
        "integer" when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer) => integer,
        "control" when value is "Continues" or "Manual" or "Indexed" => value,
        _ => throw EditorTransferError("VALUE: " + field)
    };

    private static bool SameEditorTree(XElement? before, XElement? after) => XNode.DeepEquals(before, after);

    private static McpException EditorTransferError(string error) => new("KINEMATIC_EDITOR_AXIS_TRANSFER_" + error);
}
