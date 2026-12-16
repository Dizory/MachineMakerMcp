using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp;

internal static partial class KinematicCell
{
    internal const string ModuleContract =
        "Массив {namespace,definition,addresses,parent?,mount?,origin?,rotation?,connectors?,connection?}. " +
        "addresses отображает каждый адрес модуля в адрес ячейки. parent — ID узла ячейки, mount — локальный ID, по умолчанию Base. " +
        "connectors:[{id,node,kind:head|gripper|positioner|rail|fixture|generic,role:in|out}]. " +
        "Вместо parent и mount можно задать connection:{host:'namespace:connector',mount:'локальный вход'}. " +
        "origin в мм, rotation XYZ в градусах.";

    internal const string LinkContract =
        "Межмодульные ссылки по 'namespace:node'. " +
        "Подача {kind:'toolFeed',tool,axis,coordinate:'X'|'Y'|'Z'}. " +
        "Внешний шпиндель заготовки {kind:'workpieceSpindle',workpiece,axis}. " +
        "Рабочее сочетание {kind:'setup',submachine:{id,toolNode,workpieceNode,channel,...}} использует поля обычной субмашины.";

    internal const string ReconnectionContract =
        "Массив {namespace,connection?,parent?,mount?,origin?,rotation?}. " +
        "connection:{host:'namespace:connector',mount:'локальный вход'} заменяет монтаж, " +
        "connection:null возвращает монтаж к parent и mount (по умолчанию Base). " +
        "Указанные origin в мм и rotation XYZ в градусах заменяют смещения, null сбрасывает.";

    private sealed record Connector(string Key, string Node, string CellNode, string Kind, string Role);
    internal sealed record Connection(string Host, string Mount);
    private sealed record Module(string Namespace, KinematicTree Tree, string Parent, string Mount,
        Dictionary<string, JsonElement> Fields, Dictionary<string, JsonElement> Parts,
        Dictionary<string, Connector> Connectors, Connection? Connection);

    internal static object[] GeneratorInlet(KinematicTree tree, string parent, string node, string kind)
    {
        var byId = tree.Nodes.ToDictionary(item => item.Id, StringComparer.Ordinal);
        return tree.Equipment.IsInactive(parent) || !IsFixedMount(parent, byId)
            ? [] : [new { id = "Mount", node, kind, role = "in" }];
    }

    private static bool IsFixedMount(string id, IReadOnlyDictionary<string, KinematicNode> nodes)
    {
        for (string? ancestor = id; ancestor != null; ancestor = nodes[ancestor].Parent)
            if (nodes[ancestor].Kind is not ("fixed" or "base") || nodes[ancestor].OriginExpressions != null)
                return false;
        return true;
    }

    private static Module[] ReadModules(JsonElement input, string group)
    {
        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() is < 1 or > 32)
            throw Error("required 1 to 32 modules");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return input.EnumerateArray().Select(entry =>
        {
            var fields = KinematicTree.Fields(entry, "module", "namespace", "definition", "parent", "mount",
                "origin", "rotation", "addresses", "connectors", "connection");
            string prefix = KinematicTree.ReadText(fields["namespace"], "module.namespace");
            KinematicTree.CheckId(prefix, "module.namespace");
            if (!names.Add(prefix)) throw Error("duplicate namespace " + prefix);
            var definition = fields["definition"];
            var parts = KinematicTree.Fields(definition, prefix + ".definition", "name", "group", "nodes",
                "machineDimensions", "equipment", "collisionPairs", "submachines", "latheConnectors");
            var tree = KinematicTree.ForPreview(definition);
            if (tree.Group != group) throw Error(prefix + ": group must match " + group);

            var byId = tree.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
            var ports = new Dictionary<string, Connector>(StringComparer.Ordinal);
            var portIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var port in Entries(fields["connectors"], prefix + ".connectors", 128))
            {
                var f = KinematicTree.Fields(port, prefix + ".connector", "id", "node", "kind", "role");
                string Read(string key) => KinematicTree.ReadText(f[key], prefix + ".connector." + key);
                string id = Read("id"), node = Read("node"), kind = Read("kind"), role = Read("role");
                KinematicTree.CheckId(id, prefix + ".connector.id");
                if (!portIds.Add(id) || !byId.TryGetValue(node, out var owner) || owner.Kind is "tool" or "workpiece" ||
                    kind is not ("head" or "gripper" or "positioner" or "rail" or "fixture" or "generic") || role is not ("in" or "out"))
                    throw Error(prefix + ": invalid or duplicate connector " + id);
                if (role == "in" && (tree.Equipment.IsInactive(node) || !IsFixedMount(node, byId)))
                    throw Error(prefix + ": input connector " + id + " requires an active fixed chain with numeric offsets");
                ports.Add(id, new(prefix + ":" + id, node, prefix + "_" + node, kind, role));
            }

            Connection? connection = null;
            if (fields["connection"].ValueKind != JsonValueKind.Undefined)
            {
                if (fields["parent"].ValueKind != JsonValueKind.Undefined || fields["mount"].ValueKind != JsonValueKind.Undefined)
                    throw Error(prefix + ": connection cannot be combined with parent or mount");
                var f = KinematicTree.Fields(fields["connection"], prefix + ".connection", "host", "mount");
                connection = new(KinematicTree.ReadText(f["host"], prefix + ".connection.host"),
                    KinematicTree.ReadText(f["mount"], prefix + ".connection.mount"));
                if (!ports.TryGetValue(connection.Mount, out var inlet) || inlet.Role != "in")
                    throw Error(prefix + ": connection.mount must identify a local input connector");
            }
            return new Module(prefix, tree, KinematicTree.ReadText(fields["parent"], prefix + ".parent", "Base"),
                KinematicTree.ReadText(fields["mount"], prefix + ".mount", "Base"), fields, parts, ports, connection);
        }).ToArray();
    }

    private static Dictionary<string, Connector> IndexConnectors(Module[] modules)
    {
        var connectors = modules.SelectMany(module => module.Connectors.Values).ToDictionary(port => port.Key, StringComparer.Ordinal);
        var occupied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in modules)
        {
            if (module.Connection is not { } link) continue;
            if (!connectors.TryGetValue(link.Host, out var host) || host.Role != "out" ||
                host.Kind != module.Connectors[link.Mount].Kind ||
                link.Host.StartsWith(module.Namespace + ":", StringComparison.Ordinal))
                throw Error(module.Namespace + ": connection requires an output connector of the same kind in another module");
            if (!occupied.Add(link.Host)) throw Error("output connector already occupied: " + link.Host);
        }
        return connectors;
    }

    private static IEnumerable<Module> OrderModules(Module[] modules, Dictionary<string, Connector> connectors,
        Dictionary<string, string?> available)
    {
        var pending = modules.ToList();
        while (pending.Count != 0)
        {
            int next = pending.FindIndex(module => available.ContainsKey(module.Connection is { } link
                ? connectors[link.Host].CellNode : module.Parent));
            if (next < 0)
                throw Error("unknown parent or circular connection: " + string.Join(", ", pending.Select(module => module.Namespace)));
            var module = pending[next];
            pending.RemoveAt(next);
            yield return module;
        }
    }

    private static void ApplyLinks(JsonElement? links, Module[] modules, JsonArray nodes, JsonArray submachines)
    {
        var entries = Entries(links ?? default, "links", 512);
        if (entries.Length == 0) return;
        var byReference = modules.SelectMany(module => module.Tree.Nodes.Select(node =>
            (Key: module.Namespace + ":" + node.Id, module.Namespace, Node: node, Id: module.Namespace + "_" + node.Id)))
            .ToDictionary(item => item.Key, StringComparer.Ordinal);
        var byId = nodes.Cast<JsonObject>().ToDictionary(node => node["id"]!.GetValue<string>(), StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var fields = KinematicTree.Fields(entry, "link", "kind", "tool", "axis", "coordinate", "submachine", "workpiece");
            switch (KinematicTree.ReadText(fields["kind"], "link.kind"))
            {
                case "toolFeed":
                    if (Has("submachine", "workpiece"))
                        throw Error("toolFeed takes tool, axis and coordinate");
                    var tool = Resolve(fields["tool"], "toolFeed.tool", "tool");
                    var axis = Resolve(fields["axis"], "toolFeed.axis", "linear");
                    string coordinate = KinematicTree.ReadText(fields["coordinate"], "toolFeed.coordinate");
                    if (coordinate is not ("X" or "Y" or "Z") || tool.Namespace == axis.Namespace)
                        throw Error("toolFeed requires coordinate X, Y or Z and an axis in another module");
                    string property = coordinate.ToLowerInvariant() + "Axis";
                    if (!byId[tool.Id].TryAdd(property, axis.Id))
                        throw Error(tool.Id + "." + property + " already has a feed axis");
                    break;
                case "workpieceSpindle":
                    if (Has("tool", "coordinate", "submachine"))
                        throw Error("workpieceSpindle takes workpiece and axis");
                    var holder = Resolve(fields["workpiece"], "workpieceSpindle.workpiece", "workpiece");
                    var spindle = Resolve(fields["axis"], "workpieceSpindle.axis", "rotary");
                    if (holder.Namespace == spindle.Namespace || spindle.Node.Drive != null)
                        throw Error("workpieceSpindle requires an independent rotary axis in another module");
                    if (!byId[holder.Id].TryAdd("spindleAxis", spindle.Id))
                        throw Error(holder.Id + ".spindleAxis already has a spindle");
                    byId[holder.Id]["externalSpindle"] = true;
                    break;
                case "setup":
                    if (Has("tool", "axis", "coordinate", "workpiece"))
                        throw Error("setup takes only submachine");
                    var data = fields["submachine"];
                    if (data.ValueKind != JsonValueKind.Object)
                        throw Error("link.submachine must be an object");
                    var setup = Copy(data).AsObject();
                    var cutter = Resolve(data.TryGetProperty("toolNode", out var cutterRef) ? cutterRef : default, "setup.toolNode", "tool");
                    var workpiece = Resolve(data.TryGetProperty("workpieceNode", out var workpieceRef) ? workpieceRef : default,
                        "setup.workpieceNode", "workpiece");
                    if (cutter.Namespace == workpiece.Namespace)
                        throw Error("setup must connect tool and workpiece in different modules");
                    setup["toolNode"] = cutter.Id;
                    setup["workpieceNode"] = workpiece.Id;
                    foreach (string key in new[] { "xAxis", "yAxis", "zAxis", "uAxis", "r1Axis", "r2Axis", "toolAxis", "originG54BaseNode" })
                        if (data.TryGetProperty(key, out var reference))
                            setup[key] = Resolve(reference, "setup." + key).Id;
                    submachines.Add(setup);
                    break;
                default:
                    throw Error("expected link.kind toolFeed, workpieceSpindle or setup");
            }

            bool Has(params string[] keys) => keys.Any(key => fields[key].ValueKind != JsonValueKind.Undefined);
        }

        (string Key, string Namespace, KinematicNode Node, string Id) Resolve(JsonElement value, string path, string? kind = null)
        {
            string key = KinematicTree.ReadText(value, path);
            if (!byReference.TryGetValue(key, out var node) || kind != null && node.Node.Kind != kind)
                throw Error(path + ": unknown or incompatible endpoint " + key);
            return node;
        }
    }

    private static JsonElement[] Entries(JsonElement value, string name, int maximum)
    {
        if (value.ValueKind == JsonValueKind.Undefined) return [];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > maximum)
            throw Error(name + ": expected an array with at most " + maximum + " entries");
        return value.EnumerateArray().ToArray();
    }
}
