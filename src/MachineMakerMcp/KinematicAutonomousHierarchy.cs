using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class KinematicStandard
{
    private const string AutonomousHierarchySchema = "mm.autonomous-template-hierarchy/1";

    private static bool IsTemplateHierarchy(JsonElement profile) =>
        IsProfileKind(profile, AutonomousHierarchySchema);

    private static JsonObject ResolveTemplateHierarchy(JsonElement hierarchy, string selection, string family, out JsonElement? robotInput)
    {
        var fields = KinematicTree.Fields(hierarchy, "parentProfile", "schema", "base", "layers");
        var root = fields["base"];
        var layers = fields["layers"];
        if (!IsTemplateProfile(root) || layers.ValueKind != JsonValueKind.Array || layers.GetArrayLength() is < 1 or > 16)
            throw new McpException("Expected a base templateProfile and one to sixteen autonomous hierarchy layers.");
        var definition = ReadTemplateProfile(root, selection, family, out robotInput);
        if (definition["machineSettings"] is not JsonObject settings)
            throw new McpException("Expected machineSettings in the base autonomous template profile.");

        int index = 0;
        foreach (var layer in layers.EnumerateArray())
        {
            string context = $"parentProfile.layers[{index++}]";
            var edits = KinematicTree.Fields(layer, context, "name", "setup", "properties", "robotInput");
            if (edits["setup"].ValueKind != JsonValueKind.Undefined)
                ApplyTemplateOverlay(definition, edits["setup"]);
            if (edits["name"].ValueKind != JsonValueKind.Undefined)
                definition["name"] = KinematicTree.ReadText(edits["name"], context + ".name");
            if (edits["properties"].ValueKind != JsonValueKind.Undefined)
                MergeSettings(settings, edits["properties"]);

            var input = JsonSerializer.SerializeToElement(definition, AutonomousJson);
            var tree = KinematicTree.Parse(input);
            if (tree.Nodes.Any(node => node.Image != null))
                throw new McpException("Supply image bindings in the final call's setup.nodes, outside the autonomous hierarchy.");
            var xml = KinematicXml.Build(tree, input, "Autonomous", Guid.Empty, previewOnly: true);
            if (edits["robotInput"].ValueKind != JsonValueKind.Undefined)
                robotInput = edits["robotInput"].ValueKind == JsonValueKind.Null ? null : edits["robotInput"];
            OsdTools.ValidateAutonomousRobotInput(tree, xml, robotInput);
        }
        return definition;
    }

    private static JsonObject BuildGenericAutonomous(string name, JsonElement? setup)
    {
        var definition = new JsonObject
        {
            ["name"] = name,
            ["group"] = "Milling",
            ["nodes"] = new JsonArray(new JsonObject { ["id"] = "Base", ["kind"] = "base" })
        };
        if (!setup.HasValue) return definition;
        if (setup.Value.ValueKind != JsonValueKind.Object)
            throw new McpException("Expected a definition object for Autonomous/AbstractMachine setup.");
        var overlay = new JsonObject();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in setup.Value.EnumerateObject())
        {
            if (!names.Add(field.Name)) throw new McpException("Duplicate setup field " + field.Name);
            if (field.Name == "group")
                definition["group"] = KinematicTree.ReadText(field.Value, "setup.group");
            else
                overlay.Add(field.Name, JsonNode.Parse(field.Value.GetRawText()));
        }
        ApplyTemplateOverlay(definition, JsonSerializer.SerializeToElement(overlay, AutonomousJson));
        return definition;
    }
}
