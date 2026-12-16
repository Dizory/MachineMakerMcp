using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class MillingTools
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private sealed record Draft(string Id, string Guid, string Xml, int ImageCount, bool ReadBack, string? EditorVersion,
        MillingInventory Inventory);

    [McpServerTool(Name = "check_milling_resources", ReadOnly = true),
     Description("Проверить встроенные фрезерные компоновки MCP без установленного редактора.")]
    public static string CheckMillingResources() => JsonSerializer.Serialize(new
    {
        schema = "mm.milling-resources/1", source = "built-in",
        geometry = new { name = MillingResources.Template },
        layouts = MillingGeometryProfile.Catalog.Select(layout =>
        {
            var definition = JsonSerializer.SerializeToElement(MillingGeometryKinematics.Build(layout.Id, layout));
            var tree = KinematicTree.ForPreview(definition);
            return new { id = layout.Id, axes = tree.Nodes.Count(n => n.IsMotion), parts = layout.Parts.Length };
        }).ToArray()
    });

    [McpServerTool(Name = "check_milling_files", ReadOnly = true),
     Description("Сравнить файлы перенесённого черновика Z/YX с исходным inventory по именам, размерам и SHA-256. " +
        "Не загружает схему в MachineCore и не проверяет подлинность, движения или работу в CAM.")]
    public static async Task<string> CheckMillingFiles(
        [Description("Полный локальный путь к папке станка с XML и Images.")] string path,
        [Description("Исходный объект inventory из create_milling_draft в формате mm.milling-files/1.")] JsonElement inventory,
        CancellationToken cancellationToken) =>
        JsonSerializer.Serialize(await MillingFileCheck.Compare(path, inventory, cancellationToken), JsonSerializerOptions.Web);

    [McpServerTool(Name = "create_milling_draft", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Создать черновик трёхосевой схемы Base → Y → X и Base → Z в новой временной папке. Каждое обращение создаёт отдельную копию. Для проверки входов используйте check_milling_export, для проверки шаблона — check_milling_resources. Встроенная проверка XML и OSD, без запуска СПРУТКАМ, проверки движений и CH.")]
    public static async Task<string> CreateMillingDraft(
        [Description("Полный локальный путь к *.mm.json с units=mm и SHA-256 моделей")] string path,
        [Description("Объект с nodes и bindings как в check_milling_export." + AssemblyTools.PinDescription)] JsonElement layout,
        [Description("Объект с units=mm и placements как в preview_machine_placements.")] JsonElement poses,
        CancellationToken cancellationToken,
        [Description("Оси с намеренно пустыми OSD, как в check_milling_export. Например, [\"Y\"].")] string[]? allowEmptyAxes = null,
        [Description(AssemblyTools.FixedDescription)] string[]? fixedNodeIds = null,
        [Description(MillingCard.Description)] JsonElement? card = null,
        RequestContext<ModelContextProtocol.Protocol.CallToolRequestParams>? context = null,
        [Description("Только вместе с assemblyPoses. " + AssemblyTools.PointsDescription)] JsonElement? referencePoints = null,
        [Description("Только вместе с referencePoints. " + AssemblyTools.AssemblyDescription)] JsonElement? assemblyPoses = null,
        [Description(MillingCollisionPairs.Description)] JsonElement? collisionPairs = null)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            return await Run(path, layout, poses, TimeSpan.FromSeconds(60), cancellationToken, allowEmptyAxes, fixedNodeIds,
                AssemblyTools.Argument(nameof(card), card, context),
                AssemblyTools.Argument(nameof(referencePoints), referencePoints, context),
                AssemblyTools.Argument(nameof(assemblyPoses), assemblyPoses, context),
                AssemblyTools.Argument(nameof(collisionPairs), collisionPairs, context));
        }
        finally { Gate.Release(); }
    }

    internal static async Task<string> Run(string path, JsonElement layout, JsonElement poses,
        TimeSpan timeout, CancellationToken cancellationToken, string[]? allowEmptyAxes, string[]? fixedNodeIds = null,
        JsonElement card = default, JsonElement referencePoints = default, JsonElement assemblyPoses = default,
        JsonElement collisionPairs = default)
    {
        try { MillingCollisionPairs.Parse(collisionPairs); }
        catch (InvalidDataException ex) when (MillingCollisionPairs.IsError(ex.Message))
        {
            throw new McpException(ex.Message);
        }
        var request = new Dictionary<string, object?>
        {
            [nameof(path)] = path, [nameof(layout)] = layout, [nameof(poses)] = poses,
            [nameof(allowEmptyAxes)] = allowEmptyAxes, [nameof(fixedNodeIds)] = fixedNodeIds
        };
        if (card.ValueKind != JsonValueKind.Undefined) request.Add(nameof(card), card);
        if (referencePoints.ValueKind != JsonValueKind.Undefined) request.Add(nameof(referencePoints), referencePoints);
        if (assemblyPoses.ValueKind != JsonValueKind.Undefined) request.Add(nameof(assemblyPoses), assemblyPoses);
        if (collisionPairs.ValueKind != JsonValueKind.Undefined) request.Add(nameof(collisionPairs), collisionPairs);
        return await DraftProcess.Run(false, request, timeout, cancellationToken, (text, workspace, token) =>
        {
            var draft = JsonSerializer.Deserialize<Draft>(text, JsonSerializerOptions.Web);
            int maxImages = fixedNodeIds is { Length: > 0 } ? MillingImage.MaxImages : 4;
            if (draft is not { ReadBack: true, ImageCount: >= 1 } || draft.ImageCount > maxImages ||
                !Guid.TryParse(draft.Guid, out _) || !Path.IsPathFullyQualified(draft.Xml) ||
                Path.GetFileName(draft.Xml) != draft.Id + ".xml" ||
                !string.Equals(Directory.GetParent(Path.GetFullPath(draft.Xml))?.Parent?.FullName,
                    workspace, StringComparison.OrdinalIgnoreCase) || !File.Exists(draft.Xml))
                throw new McpException("MILLING_READBACK_FAILED");
            if (draft.Inventory == null || !draft.Inventory.ValidFor(draft.Id, draft.ImageCount,
                    card.ValueKind != JsonValueKind.Undefined))
                throw new McpException(MillingInventory.Error);
            token.ThrowIfCancellationRequested();
            string result = JsonSerializer.Serialize(new
            {
                schema = "mm.milling-draft/1", template = MillingResources.Template,
                draft.Id, draft.Guid, draft.Xml, draft.ImageCount, draft.ReadBack, draft.Inventory,
                draft.EditorVersion, editorVersionStatus = draft.EditorVersion == null ? "unverified_build" : "written",
                editorVerified = false, machineCoreVerified = false, readBackScope = "standaloneXmlAndOsd",
                temporary = true, camVerified = false, motionChecked = false, chChecked = false
            }, JsonSerializerOptions.Web);
            return Task.FromResult(result);
        });
    }
}
