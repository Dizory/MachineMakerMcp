using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class KinematicStandard
{
    private const string AutonomousTemplateSchema = "mm.autonomous-template-profile/1";

    private static JsonObject PortableDefinition(JsonObject source)
    {
        var copy = source.DeepClone().AsObject();
        foreach (var node in copy["nodes"]!.AsArray()) node!.AsObject().Remove("image");
        return copy;
    }

    private static bool IsTemplateProfile(JsonElement profile) =>
        IsProfileKind(profile, AutonomousTemplateSchema);

    private static bool IsProfileKind(JsonElement profile, string kind) =>
        profile.ValueKind == JsonValueKind.Object &&
        profile.TryGetProperty("schema", out var schema) &&
        schema.ValueKind == JsonValueKind.String &&
        schema.GetString() == kind;

    private static JsonObject ReadTemplateProfile(JsonElement profile, string selection, string family, out JsonElement? robotInput)
    {
        if (IsTemplateHierarchy(profile)) return ResolveTemplateHierarchy(profile, selection, family, out robotInput);
        if (!IsTemplateProfile(profile) || !profile.TryGetProperty("selection", out var bound) || bound.ValueKind != JsonValueKind.String ||
            bound.GetString() != selection ||
            !profile.TryGetProperty("definition", out var definition) || definition.ValueKind != JsonValueKind.Object ||
            !definition.TryGetProperty("group", out var group) || group.ValueKind != JsonValueKind.String ||
            (family != "Generic" && group.GetString() != family))
            throw new McpException("Expected a templateProfile snapshot for " + selection + ".");

        if (KinematicTree.Parse(definition).Nodes.Any(node => node.Image != null))
            throw new McpException("Supply image bindings explicitly in setup.nodes, outside the template profile.");
        robotInput = profile.TryGetProperty("robotInput", out var commands) && commands.ValueKind != JsonValueKind.Null ? commands : null;
        return JsonNode.Parse(definition.GetRawText())!.AsObject();
    }

    private static void ApplyTemplateOverlay(JsonObject definition, JsonElement overlay)
    {
        if (overlay.ValueKind != JsonValueKind.Object)
            throw new McpException("Expected an object for the autonomous template setup overlay.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in overlay.EnumerateObject())
        {
            if (!fields.Add(field.Name) || field.Name is "name" or "group" or "machineSettings")
                throw new McpException("Invalid field in autonomous template setup: " + field.Name);
            if (field.Name == "nodes")
                MergeTemplateNodes(definition["nodes"]!.AsArray(), field.Value);
            else if (field.Name != "dimensionOverrides")
                definition[field.Name] = JsonNode.Parse(field.Value.GetRawText());
        }
        if (overlay.TryGetProperty("dimensionOverrides", out var dimensions))
        {
            if (fields.Contains("machineDimensions"))
                throw new McpException("Supply either machineDimensions or dimensionOverrides in an autonomous template layer.");
            if (definition["machineDimensions"] is not JsonObject target)
            {
                target = new JsonObject();
                definition["machineDimensions"] = target;
            }
            var dimensionInput = JsonSerializer.SerializeToElement(new { machineDimensions = dimensions });
            foreach (var (name, value) in KinematicDimensions.Parse(dimensionInput))
                target[name] = value;
        }
    }

    private static void MergeTemplateNodes(JsonArray nodes, JsonElement edits)
    {
        if (edits.ValueKind != JsonValueKind.Array)
            throw new McpException("Expected an array for autonomous template setup.nodes.");
        var existing = nodes.Select(node => node!.AsObject())
            .ToDictionary(node => node["id"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase);
        var edited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var patch in edits.EnumerateArray())
        {
            if (patch.ValueKind != JsonValueKind.Object ||
                !patch.TryGetProperty("id", out var identity) || identity.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(identity.GetString()))
                throw new McpException("Expected a node with an ID in autonomous template setup.nodes.");
            string id = identity.GetString()!;
            var target = existing.GetValueOrDefault(id);
            if (!edited.Add(id) || (target != null && target["id"]!.GetValue<string>() != id))
                throw new McpException("Duplicate or mismatched node ID in autonomous template setup: " + id);

            if (patch.TryGetProperty("remove", out var remove))
            {
                if (target == null || id == "Base" || remove.ValueKind != JsonValueKind.True ||
                    patch.EnumerateObject().Count() != 2 || !nodes.Remove(target))
                    throw new McpException("Invalid node removal in autonomous template setup: " + id);
                continue;
            }
            if (target == null)
            {
                target = new JsonObject { ["id"] = id };
                nodes.Add(target);
            }
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in patch.EnumerateObject())
            {
                if (!fields.Add(field.Name))
                    throw new McpException("Duplicate field in autonomous template node " + id + ": " + field.Name);
                if (field.Value.ValueKind == JsonValueKind.Null) target.Remove(field.Name);
                else if (field.Name != "id")
                    target[field.Name] = JsonNode.Parse(field.Value.GetRawText());
            }
        }
    }
}
