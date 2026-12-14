using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class AssemblyDraftTools
{
    [McpServerTool(Name = "create_milling_draft_from_assembly", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Рассчитать локальные позы из исходных поз сборки и создать черновик фрезерной схемы Z/YX в новой временной папке. Каждое обращение создаёт отдельную копию.")]
    public static async Task<string> CreateMillingDraftFromAssembly(
        [Description("Полный локальный путь к проверенному манифесту mm.assembly/1 (*.mm.json) с units=mm и SHA-256 моделей.")] string path,
        [Description("Дерево Base → Y → X и Base → Z с bindings. Обязательное поле manifestSha256 содержит SHA-256 исходных байтов проверенного манифеста в виде 64 строчных шестнадцатеричных цифр.")] JsonElement layout,
        [Description(AssemblyTools.PointsDescription)] JsonElement referencePoints,
        [Description(AssemblyTools.AssemblyDescription)] JsonElement assemblyPoses,
        CancellationToken cancellationToken,
        [Description(AssemblyTools.FixedDescription)] string[]? fixedNodeIds = null,
        [Description("Оси с намеренно пустыми OSD, как в check_milling_export. Например, [\"Y\"].")] string[]? allowEmptyAxes = null,
        [Description(MillingCard.Description)] JsonElement? card = null,
        RequestContext<CallToolRequestParams>? context = null,
        [Description(MillingCollisionPairs.Description)] JsonElement? collisionPairs = null)
    {
        if (layout.ValueKind != JsonValueKind.Object || !layout.TryGetProperty("manifestSha256", out _))
            throw new McpException("LAYOUT_PIN_REQUIRED");

        string localized = await AssemblyTools.LocalizeAssemblyPoses(path, layout, referencePoints, assemblyPoses,
            cancellationToken, fixedNodeIds);
        using var result = JsonDocument.Parse(localized);
        return await MillingTools.CreateMillingDraft(path, layout, result.RootElement.GetProperty("poses"),
            cancellationToken, allowEmptyAxes: allowEmptyAxes, fixedNodeIds: fixedNodeIds, card: card,
            context: context, referencePoints: referencePoints, assemblyPoses: assemblyPoses,
            collisionPairs: collisionPairs);
    }
}
