using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

// MachineCore uses process-wide services. Keep only a validated result in the private workspace.
internal static class DraftProcess
{
    internal static async Task<TResult> Run<T, TResult>(bool swiss, T request, TimeSpan timeout,
        CancellationToken cancellationToken, Func<string, string, CancellationToken, Task<TResult>> validate,
        bool keepWorkspace = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool hull = request is ChWorker.Job;
        bool editor = request is KinematicEditor.Job;
        bool millingGeometry = request is MillingGeometryWorker.Job;
        bool conveyor = request is ConveyorWorker.Job;
        bool robot = request is RobotTcpWorker.Job;
        string prefix = robot ? "ROBOT_TCP" : conveyor ? "CONVEYOR" : millingGeometry ? "MILLING_GEOMETRY" : editor ? "KINEMATIC_EDITOR" : hull ? "CH" : swiss ? "SWISS" : "MILLING";
        string mode = robot ? "--robot-tcp-worker" : conveyor ? "--conveyor-worker" : millingGeometry ? "--milling-geometry-worker" : editor ? "--kinematic-editor-worker" : hull ? "--ch-worker" : !swiss ? "--milling-worker" :
            request is SwissControlPair.SkeletonJob ? "--swiss-skeleton-worker" :
            request is SwissOsdDraft.Job ? "--swiss-osd-worker" :
            request is SwissFacetDraft.Job ? "--swiss-facet-worker" : "--swiss-worker";
        string? dotnet = Environment.ProcessPath;
        string dll = typeof(DraftProcess).Assembly.Location;
        if (dotnet == null || !Path.IsPathFullyQualified(dotnet) ||
            !Path.GetFileNameWithoutExtension(dotnet).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(dll) || !File.Exists(dll))
            throw new McpException(prefix + "_HOST_REQUIRED");
        string? cam = Environment.GetEnvironmentVariable("MM_CAM_EXE");
        if (!robot && (string.IsNullOrEmpty(cam) || !Path.IsPathFullyQualified(cam) ||
            Path.GetFullPath(cam).StartsWith(@"\\", StringComparison.Ordinal) ||
            !Path.GetFileName(cam).Equals("sc.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(cam)))
            throw new McpException("CAM_PATH_REQUIRED");
        if (!Path.IsPathFullyQualified(MachineTools.Root) ||
            Path.GetFullPath(MachineTools.Root).StartsWith(@"\\", StringComparison.Ordinal))
            throw new McpException(prefix + "_INSTALLATION_REQUIRED");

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
                ArgumentList = { dll, mode }
            };
            // The skeleton receipt must stay directly under TMP. Keep auxiliary TEMP
            // files in a separate directory that is removed with the private workspace.
            start.Environment["TMP"] = start.Environment["TMPDIR"] = workspace.FullName;
            start.Environment["TEMP"] = keepWorkspace ? workspace.FullName : workspace.CreateSubdirectory("temp").FullName;
            using var worker = Process.Start(start) ?? throw new McpException(prefix + "_WORKER_FAILED");
            try
            {
                var output = worker.StandardOutput.ReadToEndAsync(token);
                var errors = worker.StandardError.ReadToEndAsync(token);
                await JsonSerializer.SerializeAsync(worker.StandardInput.BaseStream, request, cancellationToken: token);
                worker.StandardInput.Close();
                await worker.WaitForExitAsync(token);
                string text = await output;
                string error = (await errors).Trim();
                if (worker.ExitCode != 0 && robot)
                    throw new McpException(RobotTcpWorker.ErrorCode(error));
                if (worker.ExitCode != 0 && conveyor)
                    throw new McpException(ConveyorWorker.ErrorCode(error));
                if (worker.ExitCode != 0 && millingGeometry)
                    throw new McpException(MillingGeometryWorker.ErrorCode(error));
                if (worker.ExitCode != 0 && editor)
                    throw new McpException(KinematicEditor.ErrorCode(error));
                if (worker.ExitCode != 0 && hull)
                    throw new McpException(error is ChWorker.InstallationError or ChWorker.InputError
                        ? error : ChWorker.GenerationError);
                if (worker.ExitCode != 0 && swiss)
                    throw new McpException(SwissLinearLimits.IsWorkerError(error) ||
                        error is "SWISS_DRAFT_PROFILE" or SwissWorker.PrecisionError or
                        SwissWorker.DimensionPrecisionError or SwissWorker.HolderPrecisionError or EditorBuild.Error or "CAM_PATH_REQUIRED"
                        or "SWISS_READBACK_FAILED" ? error : "SWISS_WORKER_FAILED");
                if (worker.ExitCode != 0)
                    throw new McpException(MillingCard.IsError(error) || MillingWorker.IsReferenceError(error) ||
                        MillingCollisionPairs.IsError(error) ||
                        error is EditorBuild.Error or MillingInventory.Error or "MILLING_INPUT_REJECTED" or "OSD_DIGEST_MISMATCH"
                        or "LAYOUT_FORMAT" or "LAYOUT_MANIFEST_MISMATCH"
                        or "CAM_PATH_REQUIRED" or "MILLING_RESOURCES_INVALID" or "POSE_MISMATCH" or "OSD_CONTENT_MISMATCH"
                        ? error : "MILLING_WORKER_FAILED");
                TResult result = await validate(text, workspace.FullName, token);
                complete = keepWorkspace;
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
            throw new McpException(prefix + "_TIMEOUT");
        }
        catch (InvalidDataException) when (swiss)
        {
            throw new McpException("SWISS_READBACK_FAILED");
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or JsonException)
        {
            throw new McpException(prefix + "_WORKER_FAILED");
        }
        finally
        {
            if (!complete && workspace.Exists && !workspace.Attributes.HasFlag(FileAttributes.ReparsePoint))
                workspace.Delete(recursive: true);
        }
    }
}
