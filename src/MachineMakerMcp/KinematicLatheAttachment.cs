using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "prepare_lathe_attachment", ReadOnly = true, Idempotent = true),
     Description("Подключить описанную ветвь патрона или револьвера к явно объявленной монтажной точке " +
         "токарного дерева. Возвращает обновлённое definition для create_kinematic_draft. " +
         "Выбирает единственную свободную точку подходящего типа или требует её ID.")]
    public static string PrepareLatheAttachment(
        [Description("Явное definition с nodes и группой Turning или MillTurn. Можно взять из generate_lathe_layout.")]
        JsonElement definition,
        [Description("Монтажные точки [{node,kind}], где kind mainChuck, subChuck или turret. " +
            "Каждая точка — отдельный fixed-узел. Свободная точка не содержит дочерних узлов.")]
        JsonElement connectors,
        [Description("Объект {kind,node,connector?}. kind — chuck или turret, node — fixed-корень " +
            "присоединяемой ветви. Для новой ветви задайте parent=Base, а её origin и rotation укажите " +
            "в локальных координатах монтажной точки. connector — ID выбранной точки, обязателен при неоднозначности.")]
        JsonElement attachment) =>
        JsonSerializer.Serialize(KinematicLatheAttachment.Prepare(definition, connectors, attachment),
            JsonSerializerOptions.Web);
}

internal static class KinematicLatheAttachment
{
    private const string ConnectorHint = "Укажите attachment.connector из connectors для выбора конкретной точки.";
    private const string LayoutHint = "В generate_lathe_layout штатные MainChuckMount, SubChuckMount и TurretMount уже заняты " +
        "осями. Для дополнительной геометрии добавьте отдельный пустой fixed-узел под нужной осью патрона или револьвера " +
        "и явно объявите его в connectors.";

    private sealed record Connector(string Node, string Kind)
    {
        internal bool Accepts(string kind) => kind == "turret" ? Kind == "turret" : Kind is "mainChuck" or "subChuck";
    }

    internal sealed record Result(string Schema, string Kind, string Node, string Connector, string ConnectorKind,
        bool AlreadyAttached, JsonElement Definition, string? SelectionHint, string LayoutHint);

    internal static Result Prepare(JsonElement definition, JsonElement connectors, JsonElement attachment)
    {
        var tree = KinematicTree.ForPreview(definition);
        if (tree.Group is not ("Turning" or "MillTurn"))
            throw Error("GROUP", "Ожидается явная схема Turning или MillTurn.");
        var fields = KinematicTree.Fields(attachment, "attachment", "kind", "node", "connector");
        string kind = KinematicTree.ReadText(fields["kind"], "attachment.kind");
        if (kind is not ("chuck" or "turret")) throw Error("TYPE", "Ожидается chuck или turret.");
        string node = KinematicTree.ReadText(fields["node"], "attachment.node");
        string? explicitConnector = fields["connector"].ValueKind == JsonValueKind.Undefined ? null :
            KinematicTree.ReadText(fields["connector"], "attachment.connector");
        var nodes = tree.Nodes.ToDictionary(item => item.Id, StringComparer.Ordinal);
        if (!nodes.TryGetValue(node, out var mount) || mount.Kind != "fixed" || tree.Equipment.IsInactive(node))
            throw Error("NODE", "Укажите ID активного fixed-узла, который служит корнем присоединяемой ветви.");
        if (connectors.ValueKind != JsonValueKind.Array || connectors.GetArrayLength() is < 1 or > 64)
            throw Error("CONNECTORS", "Ожидается от 1 до 64 явно объявленных точек.");
        var ports = new Dictionary<string, Connector>(StringComparer.Ordinal);
        foreach (var item in connectors.EnumerateArray())
        {
            var entry = KinematicTree.Fields(item, "connectors", "node", "kind");
            string id = KinematicTree.ReadText(entry["node"], "connectors.node");
            string type = KinematicTree.ReadText(entry["kind"], "connectors.kind");
            if (type is not ("mainChuck" or "subChuck" or "turret") ||
                !nodes.TryGetValue(id, out var target) || target.Kind != "fixed" ||
                !ports.TryAdd(id, new(id, type)) || id == node)
                throw Error("CONNECTORS", "Ожидаются разные ID fixed-узлов с типами mainChuck, subChuck или turret. " + LayoutHint);
        }

        var mountedSelectors = new HashSet<string>(StringComparer.Ordinal);
        var selectorBranches = new HashSet<string>(StringComparer.Ordinal);
        if (definition.TryGetProperty("equipment", out var equipment))
            foreach (var selector in equipment.EnumerateArray())
            {
                mountedSelectors.Add(selector.GetProperty("connector").GetString()!);
                foreach (var branch in selector.GetProperty("branches").EnumerateArray())
                    selectorBranches.Add(branch.GetString()!);
            }
        if (selectorBranches.Contains(node))
            throw Error("NODE", "Ветвь уже участвует в выборе сменного оборудования.");

        var children = tree.Nodes.Where(item => item.Parent != null).ToLookup(item => item.Parent!, StringComparer.Ordinal);
        bool Available(Connector port) => !tree.Equipment.IsInactive(port.Node) && !mountedSelectors.Contains(port.Node) &&
            children[port.Node].All(child => child.Id == node);
        bool DescendsFromMount(string id)
        {
            for (string? ancestor = id; ancestor != null; ancestor = nodes[ancestor].Parent)
                if (ancestor == node) return true;
            return false;
        }

        if (mount.Parent != "Base")
        {
            if (ports.TryGetValue(mount.Parent!, out var connected) && connected.Accepts(kind) && Available(connected) &&
                (explicitConnector == null || explicitConnector == connected.Node))
                return Finish(connected, definition, alreadyAttached: true);
            throw Error("ATTACHED", "Ветвь уже имеет другую родительскую связь. " + ConnectorHint);
        }

        Connector selected;
        if (explicitConnector != null)
        {
            if (!ports.TryGetValue(explicitConnector, out var target) || !target.Accepts(kind) ||
                DescendsFromMount(target.Node))
                throw Error("CONNECTOR", "ID не обозначает подходящую монтажную точку вне присоединяемой ветви. " + LayoutHint);
            if (!Available(target))
                throw Error("OCCUPIED", "Выбранная точка занята или неактивна. " + LayoutHint);
            selected = target;
        }
        else
        {
            var matches = ports.Values.Where(port => port.Accepts(kind) && Available(port) &&
                !DescendsFromMount(port.Node)).ToArray();
            if (matches.Length == 0)
                throw Error("UNAVAILABLE", "Свободной монтажной точки нужного типа нет. " + LayoutHint);
            if (matches.Length > 1)
                throw Error("AMBIGUOUS", $"Подходящие точки: {string.Join(", ", matches.Select(port => port.Node))}. {ConnectorHint}");
            selected = matches[0];
        }

        var changed = JsonNode.Parse(definition.GetRawText())!.AsObject();
        var branchRoot = changed["nodes"]!.AsArray().Single(item => (string?)item?["id"] == node)!;
        branchRoot["parent"] = selected.Node;
        var result = JsonSerializer.SerializeToElement(changed);
        _ = KinematicTree.ForPreview(result);
        return Finish(selected, result, alreadyAttached: false);

        Result Finish(Connector port, JsonElement output, bool alreadyAttached) => new(
            "mm.lathe-attachment/1", kind, node, port.Node, port.Kind, alreadyAttached, output,
            explicitConnector == null ? ConnectorHint : null, LayoutHint);
    }

    private static McpException Error(string reason, string details) =>
        new($"KINEMATIC_LATHE_ATTACHMENT_{reason}: {details}");
}
