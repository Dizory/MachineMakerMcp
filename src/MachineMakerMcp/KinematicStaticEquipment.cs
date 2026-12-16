using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_static_equipment", ReadOnly = true, Idempotent = true),
     Description("Добавляет съёмный стол FixedTable или неподвижный объект FixedObject к явной модели.")]
    public static string GenerateStaticEquipment(
        [Description("Исходное definition.nodes.")] JsonElement definition,
        [Description("Профиль {id,parent,mechanism,origin?,rotation?,image?,surface?,holder?}. " +
            "FixedTable требует holder {id,number,channel?,origin?,rotation?}; surface — рама {origin?,rotation?}. " +
            "FixedObject принимает локальный image {path,sha256,...}.")] JsonElement setup)
    {
        var tree = KinematicTree.Parse(definition);
        var fields = KinematicTree.Fields(setup, "setup", "id", "parent", "mechanism", "origin", "rotation",
            "image", "surface", "holder");
        string Read(string key) => KinematicTree.ReadText(fields[key], "setup." + key);
        string id = Read("id"), parent = Read("parent"), mechanism = Read("mechanism");
        if (mechanism is not ("FixedTable" or "FixedObject"))
            throw new McpException("STATIC_EQUIPMENT: expected FixedTable or FixedObject");
        if (!tree.Nodes.Any(node => node.Id == parent && node.Kind is not ("tool" or "workpiece")) ||
            tree.Equipment.IsInactive(parent))
            throw new McpException("STATIC_EQUIPMENT: parent must be an active base, axis or fixed node");

        var output = JsonNode.Parse(definition.GetRawText())!.AsObject();
        var nodes = output["nodes"]!.AsArray();
        string mount = id + "Mount";
        Add(mount, "fixed", parent, fields, "origin", "rotation");
        Add(id, "fixed", mount, fields, "image");

        string? fixture = null;
        if (mechanism == "FixedTable")
        {
            fixture = id + "Surface";
            var surface = fields["surface"].ValueKind == JsonValueKind.Undefined
                ? JsonSerializer.SerializeToElement(new { }) : fields["surface"];
            Add(fixture, "fixed", id, KinematicTree.Fields(surface, "setup.surface", "origin", "rotation"),
                "origin", "rotation");
            var holder = KinematicTree.Fields(fields["holder"], "setup.holder", "id", "number", "channel", "origin", "rotation");
            Add(KinematicTree.ReadText(holder["id"], "setup.holder.id"), "workpiece", fixture, holder,
                "number", "channel", "origin", "rotation");
        }
        else if (fields["holder"].ValueKind != JsonValueKind.Undefined ||
            fields["surface"].ValueKind != JsonValueKind.Undefined)
            throw new McpException("STATIC_EQUIPMENT: surface and holder are available on FixedTable");

        if (output["equipment"] == null) output["equipment"] = new JsonArray();
        output["equipment"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
        {
            connector = mount, selector = id + "Selector", emptyNode = id + "Empty",
            activeNode = id, branches = new[] { id }, mechanism
        }));

        var result = JsonSerializer.SerializeToElement(output);
        var parsed = KinematicTree.Parse(result);
        var connectors = KinematicCell.GeneratorInlet(parsed, parent, mount, mechanism == "FixedTable" ? "table" : "generic").ToList();
        if (fixture != null) connectors.Add(new { id = "Fixture", node = fixture, kind = "fixture", role = "out" });
        return JsonSerializer.Serialize(new
        {
            definition = result, cellConnectors = connectors, recipe = new { definition, setup }
        }, JsonSerializerOptions.Web);

        void Add(string nodeId, string kind, string owner, Dictionary<string, JsonElement> source, params string[] keys)
        {
            var node = new JsonObject { ["id"] = nodeId, ["parent"] = owner, ["kind"] = kind };
            foreach (string key in keys)
                if (source[key].ValueKind != JsonValueKind.Undefined)
                    node[key] = JsonNode.Parse(source[key].GetRawText());
            nodes.Add(node);
        }
    }
}
