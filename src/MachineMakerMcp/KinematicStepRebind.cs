using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "rebind_step_models", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Предложить замену OSD в явном definition.nodes после повторной convert_step_to_osd. " +
        "Сопоставляет полные пути имён вхождений в двух закреплённых манифестах. " +
        "Возвращает draftArguments только после разрешения всех соответствий и проверок размещения. " +
        "В исходных файлах ничего не записывает.")]
    public static async Task<string> RebindStepModels(
        [Description("Явное definition с nodes и существующими image из старого пакета STEP.")] JsonElement definition,
        [Description("Локальный manifestPath из старого результата convert_step_to_osd.")] string oldManifestPath,
        [Description("Точный manifestSha256 старого результата.")] string oldManifestSha256,
        [Description("Локальный manifestPath из нового результата convert_step_to_osd.")] string newManifestPath,
        [Description("Точный manifestSha256 нового результата.")] string newManifestSha256,
        [Description("Массив [{target,newNodeId?,confirmPlacementSha256?}]. target — ID узла definition, " +
            "newNodeId — явный выбор узла из нового манифеста при переименовании или неоднозначности. " +
            "При изменении OSD payload, включая запечённую в вершины геометрию, сначала проверьте её размещение " +
            "и укажите confirmPlacementSha256 с SHA-256 нового OSD для этого target. " +
            "Изменённая OSD Matrix всегда блокирует замену. Геометрия из других пакетов и пустые оси сохраняются.")]
        JsonElement? bindings = null,
        CancellationToken cancellationToken = default) =>
        JsonSerializer.Serialize(await KinematicStepRebind.Rebind(definition, oldManifestPath, oldManifestSha256,
            newManifestPath, newManifestSha256, bindings, cancellationToken), JsonSerializerOptions.Web);
}

internal static partial class KinematicStepRebind
{
    private sealed record Choice(string? NewNodeId, string? ConfirmPlacementSha256);
    private sealed record Candidate(string NodeId, string Sha256);
    private sealed record Binding(string Target, string Status, string OldNodeId, string? NewNodeId = null,
        string? NewSha256 = null, string? Reason = null, Candidate[]? Candidates = null);

    internal static async Task<object> Rebind(JsonElement definition, string oldPath, string oldPin,
        string newPath, string newPin, JsonElement? bindings, CancellationToken token)
    {
        var choices = ReadChoices(bindings);
        var tree = KinematicTree.ForPreview(definition);
        var pathIds = new Dictionary<(int Parent, string Name), int>();
        var oldPackage = await ReadPackage(oldPath, oldPin, pathIds, token);
        var newPackage = await ReadPackage(newPath, newPin, pathIds, token);
        var reports = new List<Binding>();
        var updates = new Dictionary<string, Occurrence>(StringComparer.Ordinal);
        var forward = new Dictionary<string, string>(StringComparer.Ordinal);
        var reverse = new Dictionary<string, string>(StringComparer.Ordinal);
        bool blocked = false;

        foreach (var node in tree.Nodes)
        {
            token.ThrowIfCancellationRequested();
            if (node.Image is not { } image ||
                !oldPackage.ByFile.TryGetValue(image.Path.Replace('/', '\\'), out var source)) continue;

            if (image.Sha256 != source.Sha256) throw Error(node.Id, "existing image SHA-256 differs from the old manifest");
            var before = await oldPackage.Image(source, token);
            if (before.metadataOnly)
            {
                reports.Add(new(node.Id, "preservedEmpty", source.NodeId));
                continue;
            }

            choices.Remove(node.Id, out var choice);
            Occurrence? selected;
            if (choice?.NewNodeId is { } explicitId)
            {
                if (!newPackage.ByNode.TryGetValue(explicitId, out selected))
                    throw Error(node.Id, "newNodeId does not identify a model in the new manifest");
            }
            else
            {
                var candidates = newPackage.ByNamePath.GetValueOrDefault(source.NamePath) ?? [];
                if (!oldPackage.UniqueNamePaths.Contains(source.NamePath) ||
                    !newPackage.UniqueNamePaths.Contains(source.NamePath) || candidates.Length != 1)
                {
                    string reason = source.NamePath == 0 ? "unnamedPath" : candidates.Length == 0 ? "missingNamePath" : "ambiguousNamePath";
                    reports.Add(new(node.Id, "explicitMatchRequired", source.NodeId, Reason: reason,
                        Candidates: candidates.Select(match => new Candidate(match.NodeId, match.Sha256)).ToArray()));
                    blocked = true;
                    continue;
                }
                selected = candidates[0];
            }

            string newId = selected.NodeId;
            string newHash = selected.Sha256;
            if ((forward.TryGetValue(source.NodeId, out string? previousNew) && previousNew != newId) ||
                (reverse.TryGetValue(newId, out string? previousOld) && previousOld != source.NodeId))
            {
                reports.Add(new(node.Id, "mappingConflict", source.NodeId, newId, newHash, "occurrencesMustMatchOneToOne"));
                blocked = true;
                continue;
            }
            forward[source.NodeId] = newId;
            reverse[newId] = source.NodeId;

            var after = await newPackage.Image(selected, token);
            if (after.metadataOnly || !before.matrixRowMajor.SequenceEqual(after.matrixRowMajor))
            {
                reports.Add(new(node.Id, "placementRejected", source.NodeId, newId, newHash,
                    after.metadataOnly ? "newModelIsEmpty" : "osdMatrixChanged"));
                blocked = true;
                continue;
            }
            if (choice?.ConfirmPlacementSha256 is { } confirmed && confirmed != newHash)
                throw Error(node.Id, "confirmPlacementSha256 does not match the selected new OSD");
            if (before.payloadSha256 != after.payloadSha256 && choice?.ConfirmPlacementSha256 == null)
            {
                reports.Add(new(node.Id, "placementConfirmationRequired", source.NodeId, newId, newHash,
                    "osdPayloadChanged"));
                blocked = true;
                continue;
            }

            string matchReason = choice?.NewNodeId != null ? "explicitNode" : "uniqueNamePath";
            reports.Add(new(node.Id, "verified", source.NodeId, newId, newHash, matchReason));
            updates.Add(node.Id, selected);
        }

        if (choices.Count != 0) throw Error(choices.Keys.First(), "target has no non-empty image from the old manifest");
        var result = new Dictionary<string, object?>
        {
            ["schema"] = "mm.step-rebind/1", ["bindings"] = reports,
            ["status"] = blocked ? "blocked" : updates.Count == 0 ? "unchanged" : "ready"
        };
        if (!blocked && updates.Count != 0)
        {
            var updated = JsonNode.Parse(definition.GetRawText())!.AsObject();
            foreach (var item in updated["nodes"]!.AsArray())
            {
                var node = item!.AsObject();
                if (!updates.TryGetValue(node["id"]!.GetValue<string>(), out var replacement)) continue;
                var image = node["image"]!.AsObject();
                image["path"] = replacement.Path;
                image["sha256"] = replacement.Sha256;
            }
            result["draftArguments"] = new { definition = updated };
        }
        return result;
    }

    private static Dictionary<string, Choice> ReadChoices(JsonElement? bindings)
    {
        var choices = new Dictionary<string, Choice>(StringComparer.Ordinal);
        if (bindings is not { } list) return choices;
        if (list.ValueKind != JsonValueKind.Array) throw Error("bindings", "expected an array");
        foreach (var item in list.EnumerateArray())
        {
            var fields = KinematicTree.Fields(item, "bindings", "target", "newNodeId", "confirmPlacementSha256");
            string target = KinematicTree.ReadText(fields["target"], "bindings.target");
            // The root occurrence is explicitly identified by the empty string in mm.assembly/1.
            string? node = fields["newNodeId"].ValueKind switch
            {
                JsonValueKind.Undefined => null,
                JsonValueKind.String => fields["newNodeId"].GetString(),
                _ => throw Error(target, "newNodeId must be a string")
            };
            string? sha = fields["confirmPlacementSha256"].ValueKind == JsonValueKind.Undefined ? null :
                KinematicTree.ReadText(fields["confirmPlacementSha256"], "bindings.confirmPlacementSha256");
            if (sha != null && (sha.Length != 64 || !sha.All(char.IsAsciiHexDigitLower)))
                throw Error(target, "confirmPlacementSha256 must be a lowercase SHA-256 digest");
            if (node == null && sha == null) throw Error(target, "provide an explicit selection or placement confirmation");
            if (!choices.TryAdd(target, new Choice(node, sha))) throw Error(target, "duplicate target");
        }
        return choices;
    }

    private static McpException Error(string target, string reason) => new($"KINEMATIC_STEP_REBIND: {target}: {reason}");
}
