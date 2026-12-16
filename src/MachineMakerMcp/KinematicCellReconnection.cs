using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp;

internal static partial class KinematicCell
{
    private static bool ChangeConnections(JsonArray modules, JsonElement? reconnect, JsonElement? selections)
    {
        var changes = Entries(reconnect ?? default, "reconnect", 32);
        var equipment = Entries(selections ?? default, "equipmentSelections", 512);
        if (changes.Length == 0 && equipment.Length == 0) return false;
        var byNamespace = modules.Cast<JsonObject>().ToDictionary(module => module["namespace"]!.GetValue<string>(), StringComparer.Ordinal);
        var edited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            var f = KinematicTree.Fields(change, "reconnect", "namespace", "connection", "parent", "mount", "origin", "rotation");
            string key = KinematicTree.ReadText(f["namespace"], "reconnect.namespace");
            if (!byNamespace.TryGetValue(key, out var module) || !edited.Add(key))
                throw Error("unknown or duplicate module for reconnection: " + key);
            if (f["connection"].ValueKind != JsonValueKind.Undefined)
            {
                module.Remove("connection");
                module.Remove("parent");
                module.Remove("mount");
                if (f["connection"].ValueKind != JsonValueKind.Null)
                {
                    if (f["parent"].ValueKind != JsonValueKind.Undefined || f["mount"].ValueKind != JsonValueKind.Undefined)
                        throw Error(key + ": connection cannot be combined with parent or mount");
                    module["connection"] = Copy(f["connection"]);
                }
            }
            foreach (string field in new[] { "parent", "mount", "origin", "rotation" })
            {
                if (f[field].ValueKind == JsonValueKind.Null) module.Remove(field);
                else if (f[field].ValueKind != JsonValueKind.Undefined) module[field] = Copy(f[field]);
            }
        }

        edited.Clear();
        foreach (var selection in equipment)
        {
            var f = KinematicTree.Fields(selection, "equipmentSelection", "selector", "activeNode");
            string selector = KinematicTree.ReadText(f["selector"], "equipmentSelection.selector");
            string active = KinematicTree.ReadText(f["activeNode"], "equipmentSelection.activeNode");
            string[] reference = selector.Split(':');
            if (reference.Length != 2 || !byNamespace.TryGetValue(reference[0], out var module) || !edited.Add(selector) ||
                module["definition"]!["equipment"] is not JsonArray declared)
                throw Error("unknown or duplicate selector: " + selector);
            var entry = declared.Cast<JsonObject>().SingleOrDefault(item =>
                item["selector"]!.GetValue<string>() == reference[1]);
            if (entry == null) throw Error("unknown selector: " + selector);
            entry["activeNode"] = active;
        }
        return true;
    }
}
