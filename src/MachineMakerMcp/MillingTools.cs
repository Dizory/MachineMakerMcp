using System.ComponentModel;
using System.Diagnostics;
using System.Text;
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
     Description("Проверить наличие и SHA-256 шаблона MillMachine_3d_Z_Tool_YX_Workpiece и MillingMachineExtensions в локальном resources.assets. Не проверяет входы, загрузку в CAM или запись схемы.")]
    public static string CheckMillingResources() =>
        JsonSerializer.Serialize(MillingResources.Inspect(MachineTools.Root), JsonSerializerOptions.Web);

    [McpServerTool(Name = "check_milling_files", ReadOnly = true),
     Description("Сравнить файлы перенесённого черновика Z/YX с исходным inventory по именам, размерам и SHA-256. " +
        "Не загружает схему в MachineCore и не проверяет подлинность, движения или работу в CAM.")]
    public static async Task<string> CheckMillingFiles(
        [Description("Полный локальный путь к папке станка с XML и Images.")] string path,
        [Description("Исходный объект inventory из create_milling_draft в формате mm.milling-files/1.")] JsonElement inventory,
        CancellationToken cancellationToken) =>
        JsonSerializer.Serialize(await MillingFileCheck.Compare(path, inventory, cancellationToken), JsonSerializerOptions.Web);

    [McpServerTool(Name = "create_milling_draft", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Создать черновик трёхосевой схемы Base → Y → X и Base → Z в новой временной папке. Каждое обращение создаёт отдельную копию. Для проверки входов используйте check_milling_export, для проверки шаблона — check_milling_resources. Проверяется чтение в MachineCore, без запуска СПРУТКАМ, проверки движений и CH.")]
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
        [Description("Только вместе с referencePoints. " + AssemblyTools.AssemblyDescription)] JsonElement? assemblyPoses = null)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            return await Run(path, layout, poses, TimeSpan.FromSeconds(60), cancellationToken, allowEmptyAxes, fixedNodeIds,
                AssemblyTools.Argument(nameof(card), card, context),
                AssemblyTools.Argument(nameof(referencePoints), referencePoints, context),
                AssemblyTools.Argument(nameof(assemblyPoses), assemblyPoses, context));
        }
        finally { Gate.Release(); }
    }

    internal static async Task<string> Run(string path, JsonElement layout, JsonElement poses,
        TimeSpan timeout, CancellationToken cancellationToken, string[]? allowEmptyAxes, string[]? fixedNodeIds = null,
        JsonElement card = default, JsonElement referencePoints = default, JsonElement assemblyPoses = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? dotnet = Environment.ProcessPath;
        string dll = typeof(MillingTools).Assembly.Location;
        if (dotnet == null || !Path.IsPathFullyQualified(dotnet) ||
            !Path.GetFileNameWithoutExtension(dotnet).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(dll) || !File.Exists(dll))
            throw new McpException("MILLING_HOST_REQUIRED");
        string? cam = Environment.GetEnvironmentVariable("MM_CAM_EXE");
        if (string.IsNullOrEmpty(cam) || !Path.IsPathFullyQualified(cam) ||
            Path.GetFullPath(cam).StartsWith(@"\\", StringComparison.Ordinal) ||
            !Path.GetFileName(cam).Equals("sc.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(cam))
            throw new McpException("CAM_PATH_REQUIRED");
        if (!Path.IsPathFullyQualified(MachineTools.Root) ||
            Path.GetFullPath(MachineTools.Root).StartsWith(@"\\", StringComparison.Ordinal))
            throw new McpException("MILLING_INSTALLATION_REQUIRED");

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var token = limit.Token;
        var workspace = Directory.CreateTempSubdirectory("MachineMakerDraft-");
        bool complete = false;
        try
        {
            var start = new ProcessStartInfo(dotnet)
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                ArgumentList = { dll, "--milling-worker" }
            };
            foreach (var key in new[] { "TEMP", "TMP", "TMPDIR" }) start.Environment[key] = workspace.FullName;
            using var worker = Process.Start(start) ?? throw new McpException("MILLING_WORKER_FAILED");
            try
            {
                var output = worker.StandardOutput.ReadToEndAsync(token);
                var errors = worker.StandardError.ReadToEndAsync(token);
                var request = new Dictionary<string, object?>
                {
                    [nameof(path)] = path, [nameof(layout)] = layout, [nameof(poses)] = poses,
                    [nameof(allowEmptyAxes)] = allowEmptyAxes, [nameof(fixedNodeIds)] = fixedNodeIds
                };
                if (card.ValueKind != JsonValueKind.Undefined) request.Add(nameof(card), card);
                if (referencePoints.ValueKind != JsonValueKind.Undefined) request.Add(nameof(referencePoints), referencePoints);
                if (assemblyPoses.ValueKind != JsonValueKind.Undefined) request.Add(nameof(assemblyPoses), assemblyPoses);
                await JsonSerializer.SerializeAsync(worker.StandardInput.BaseStream, request, cancellationToken: token);
                worker.StandardInput.Close();
                await worker.WaitForExitAsync(token);
                string text = await output;
                string error = (await errors).Trim();
                if (worker.ExitCode != 0)
                    throw new McpException(MillingCard.IsError(error) || MillingWorker.IsReferenceError(error) ||
                        error is EditorBuild.Error or MillingInventory.Error or "MILLING_INPUT_REJECTED" or "OSD_DIGEST_MISMATCH"
                        or "LAYOUT_FORMAT" or "LAYOUT_MANIFEST_MISMATCH"
                        or "CAM_PATH_REQUIRED" or "MILLING_RESOURCES_INVALID" or "POSE_MISMATCH" or "OSD_CONTENT_MISMATCH"
                        ? error : "MILLING_WORKER_FAILED");
                var draft = JsonSerializer.Deserialize<Draft>(text, JsonSerializerOptions.Web);
                int maxImages = fixedNodeIds is { Length: > 0 } ? MillingImage.MaxImages : 4;
                if (draft is not { ReadBack: true, ImageCount: >= 1 } || draft.ImageCount > maxImages ||
                    !Guid.TryParse(draft.Guid, out _) || !Path.IsPathFullyQualified(draft.Xml) ||
                    Path.GetFileName(draft.Xml) != draft.Id + ".xml" ||
                    !string.Equals(Directory.GetParent(Path.GetFullPath(draft.Xml))?.Parent?.FullName,
                        workspace.FullName, StringComparison.OrdinalIgnoreCase) || !File.Exists(draft.Xml))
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
                    editorVerified = false,
                    temporary = true, camVerified = false, motionChecked = false, chChecked = false
                }, JsonSerializerOptions.Web);
                complete = true;
                return result;
            }
            finally
            {
                if (!worker.HasExited)
                {
                    try { worker.Kill(); }
                    catch (InvalidOperationException) when (worker.HasExited) { }
                    await worker.WaitForExitAsync(CancellationToken.None);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new McpException("MILLING_TIMEOUT");
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or JsonException)
        {
            throw new McpException("MILLING_WORKER_FAILED");
        }
        finally
        {
            if (!complete && workspace.Exists && !workspace.Attributes.HasFlag(FileAttributes.ReparsePoint))
                workspace.Delete(recursive: true);
        }
    }
}
