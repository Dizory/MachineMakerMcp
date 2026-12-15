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
         "токарного дерева. Для нативного разъёма из definition.latheConnectors возвращает данные стыковки " +
         "или создаёт сменную ветвь при mount=true. Для фиксированного узла возвращает обновлённое definition.")]
    public static string PrepareLatheAttachment(
        [Description("Явное definition с nodes и группой Turning или MillTurn. Можно взять из generate_lathe_layout.")]
        JsonElement definition,
        [Description("Объект {kind,node,connector?,connectorOwner?,mount?}. kind — chuck или turret, node — fixed-корень " +
            "присоединяемой ветви. Для новой ветви задайте parent=Base, а её origin и rotation укажите " +
            "в локальных координатах монтажной точки. connector — ID выбранной точки, обязателен при неоднозначности. " +
            "Для повторяющегося ID нативного разъёма укажите connectorOwner, например Schema/AxisX.")]
        JsonElement attachment,
        [Description("Монтажные точки [{node,kind}], где kind mainChuck, subChuck или turret. " +
            "Каждая точка — отдельный fixed-узел. Если не переданы, ищутся нативные разъёмы из definition.latheConnectors.")]
        JsonElement? connectors = null) =>
        JsonSerializer.Serialize(KinematicLatheAttachment.Prepare(definition, connectors ?? default, attachment),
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
        bool AlreadyAttached, JsonElement Definition, string? SelectionHint, string LayoutHint,
        KinematicLatheConnectors.Descriptor? NativeConnector = null);

    private static JsonElement Mount(JsonElement definition, KinematicNode owner, KinematicLatheConnectors.Descriptor port,
        string branch)
    {
        var output = JsonNode.Parse(definition.GetRawText())!.AsObject();
        var nodes = output["nodes"]!.AsArray();
        var points = output["latheConnectors"]!.AsArray();
        if (points.Where(p => (string?)p!["id"] == port.Id).ToArray() is not [var selected])
            throw Error("MOUNT", "Для установки дайте разъёму уникальный ID.");
        var point = selected!.AsObject();
        string selector = port.Id + "Selector", empty = port.Id + "Empty";
        point["selector"] = selector;
        point.Remove("origin");
        point.Remove("rotation");
        nodes.Single(n => (string?)n!["id"] == branch)!["parent"] = port.Id;
        double[] origin = port.Origin!, rotation = port.Rotation!;
        // The XML mounting frame is in the rotary joint's basis. The explicit tree uses the author's frame.
        if (owner.Kind == "rotary")
        {
            var local = owner with { Kind = "fixed", Origin = origin, Rotation = rotation };
            var m = KinematicPoses.Multiply(KinematicXml.Basis(owner), KinematicPoses.JointMatrix(local, 0, false));
            origin = [m[3], m[7], m[11]];
            double c = double.Hypot(m[0], m[4]);
            rotation = [Math.Atan2(c > 1e-12 ? m[9] : -m[6], c > 1e-12 ? m[10] : m[5]) * 180 / Math.PI,
                Math.Atan2(-m[8], c) * 180 / Math.PI, c > 1e-12 ? Math.Atan2(m[4], m[0]) * 180 / Math.PI : 0];
        }
        nodes.Add(JsonSerializer.SerializeToNode(new { id = port.Id, kind = "fixed", parent = owner.Id, origin, rotation }));
        if (output["equipment"] == null) output["equipment"] = new JsonArray();
        output["equipment"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
        {
            connector = port.Id, selector, emptyNode = empty, activeNode = branch, branches = new[] { branch }
        }));
        return JsonSerializer.SerializeToElement(output);
    }

    internal static Result Prepare(JsonElement definition, JsonElement connectors, JsonElement attachment)
    {
        var tree = KinematicTree.ForPreview(definition, out var xml);
        if (tree.Group is not ("Turning" or "MillTurn"))
            throw Error("GROUP", "Ожидается явная схема Turning или MillTurn.");
        var fields = KinematicTree.Fields(attachment, "attachment", "kind", "node", "connector", "connectorOwner", "mount");
        bool install = fields["mount"].ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.False => false,
            JsonValueKind.True when connectors.ValueKind == JsonValueKind.Undefined => true,
            _ => throw Error("MOUNT", "mount=true доступен только для latheConnectors.")
        };
        string kind = KinematicTree.ReadText(fields["kind"], "attachment.kind");
        if (kind is not ("chuck" or "turret")) throw Error("TYPE", "Ожидается chuck или turret.");
        string node = KinematicTree.ReadText(fields["node"], "attachment.node");
        string? explicitConnector = fields["connector"].ValueKind == JsonValueKind.Undefined ? null :
            KinematicTree.ReadText(fields["connector"], "attachment.connector");
        var nodes = tree.Nodes.ToDictionary(item => item.Id, StringComparer.Ordinal);
        if (!nodes.TryGetValue(node, out var mount) || mount.Kind != "fixed" || tree.Equipment.IsInactive(node))
            throw Error("NODE", "Укажите ID активного fixed-узла, который служит корнем присоединяемой ветви.");
        if (connectors.ValueKind == JsonValueKind.Undefined)
        {
            string? owner = fields["connectorOwner"].ValueKind == JsonValueKind.Undefined ? null :
                KinematicTree.ReadText(fields["connectorOwner"], "attachment.connectorOwner");
            if (owner == "Base") owner = "Schema";
            if (mount.Parent != "Base")
                throw Error("ATTACHED", "Для подбора нативного разъёма укажите отдельную ветвь с parent=Base.");
            var matches = KinematicLatheConnectors.Describe(xml.Root!.Element("SCType")!).Where(port =>
                port.Empty && (explicitConnector == null || port.Id == explicitConnector) &&
                (owner == null || port.Owner == owner || !owner.Contains('/') && port.Owner.EndsWith("/" + owner,
                    StringComparison.Ordinal)) &&
                (kind == "chuck" ? port.Kind is "mainChuck" or "subChuck" : port.Kind == "turret") &&
                !port.Owner.Split('/').Contains(node, StringComparer.Ordinal)).ToArray();
            if (matches.Length == 0)
                throw Error("UNAVAILABLE", "Свободный нативный разъём нужного типа не найден в latheConnectors.");
            if (matches.Length != 1)
                throw Error("AMBIGUOUS", "Укажите attachment.connector и при необходимости attachment.connectorOwner. " +
                    string.Join(", ", matches.Select(port => port.Owner + "/" + port.Id)));
            var port = matches[0];
            if (install)
            {
                string parent = port.Owner == "Schema" ? "Base" : port.Owner.Split('/')[^1];
                if (!nodes.TryGetValue(parent, out var ownerNode) || tree.Equipment.IsInactive(parent) ||
                    port.Origin == null || port.Rotation == null || nodes.ContainsKey(port.Id))
                    throw Error("MOUNT", "Нужны активный родитель, уникальный ID точки и числовая поза.");
                var resultDefinition = Mount(definition, ownerNode, port, node);
                _ = KinematicTree.ForPreview(resultDefinition, out var output);
                var installed = KinematicLatheConnectors.Describe(output.Root!.Element("SCType")!)
                    .Single(p => p.Owner == port.Owner && p.Id == port.Id);
                if (installed.Empty) throw Error("MOUNT", "Ветвь не установлена.");
                return new("mm.lathe-attachment/1", kind, node, port.Id, port.Kind, false, resultDefinition, null,
                    "Монтажная точка теперь управляет активной ветвью equipment.", installed);
            }
            return new("mm.lathe-attachment/1", kind, node, port.Id, port.Kind, false, definition,
                explicitConnector == null ? "Для явного выбора укажите attachment.connector." : null,
                "Используйте данные разъёма при отдельной установке оборудования в MachineMaker.", port);
        }
        if (fields["connectorOwner"].ValueKind != JsonValueKind.Undefined)
            throw Error("CONNECTOR", "attachment.connectorOwner применяется только к нативным разъёмам.");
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
