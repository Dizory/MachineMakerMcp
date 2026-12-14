using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class StepTools
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly List<(string Directory, Dictionary<string, string> Files)> Results = [];
    private const string Manifest = "pair.mm.json";

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [McpServerTool(Name = "import_step_assembly", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Экспериментальный импорт только пяти контрольных STEP Pair (мм, см, м) и Twin CD/DC на проверенных " +
        "сборках 19 и 20. Манифест и OSD временные до конца сеанса. Единицы неизвестны. Для проверки " +
        "передайте manifestPath и layout.manifestSha256 в inspect_machine_layout.")]
    public static async Task<string> ImportStepAssembly(
        [Description("Абсолютный локальный путь к контрольному .step или .stp")] string path,
        [Description("SHA-256 всех байтов STEP, 64 строчные шестнадцатеричные цифры")] string sourceSha256,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (sourceSha256 is not { Length: 64 } || !sourceSha256.All(char.IsAsciiHexDigitLower))
            throw new McpException("STEP_DIGEST_FORMAT");
        if (string.IsNullOrEmpty(path) || !(path.EndsWith(".step", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".stp", StringComparison.OrdinalIgnoreCase)))
            throw new McpException("STEP_PATH");

        await Gate.WaitAsync(cancellationToken);
        try
        {
            string local;
            try { local = LocalSnapshot.LocalPath(path, "STEP_PATH"); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            { throw new McpException("STEP_NOT_FOUND"); }
            var input = await LocalSnapshot.Read(local, "STEP", cancellationToken, 4998);
            if (Digest(input) != sourceSha256) throw new McpException("STEP_DIGEST_MISMATCH");
            if (!StepWorker.Supports(sourceSha256, input.Length)) throw new McpException("STEP_FIXTURE_REQUIRED");
            return await Import(input, sourceSha256, Installation(), cancellationToken);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception
            or InvalidDataException or JsonException or ArgumentException)
        { throw new McpException("STEP_IMPORT_FAILED"); }
        finally { Gate.Release(); }
    }

    private static string Installation()
    {
        var basePath = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        foreach (var version in new[] { "19", "20" })
        {
            string path = Path.Combine(basePath, "Sprut Technology", "SprutCAM", "Version " + version, "MachineMaker");
            if (Path.IsPathFullyQualified(MachineTools.Root) &&
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(MachineTools.Root))
                    .Equals(path, StringComparison.OrdinalIgnoreCase))
                return version;
        }
        throw new McpException("STEP_INSTALLATION_REQUIRED");
    }

    private static async Task ConvertInChild(string job, string scratch, string version, string digest,
                                             CancellationToken token)
    {
        var host = Environment.ProcessPath;
        var assembly = typeof(StepTools).Assembly.Location;
        if (host == null || !Path.IsPathFullyQualified(host) ||
            !Path.GetFileName(host).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(assembly) || !File.Exists(assembly))
            throw new McpException("STEP_HOST_REQUIRED");
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = job, RedirectStandardInput = true, RedirectStandardError = true,
            RedirectStandardOutput = true, ArgumentList = { assembly, "--step-worker", version, digest }
        };
        foreach (string key in new[] { "TEMP", "TMP", "TMPDIR" }) start.Environment[key] = scratch;
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new McpException("STEP_WORKER_FAILED");
        try
        {
            child.StandardInput.Close();
            var output = child.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
            var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await child.WaitForExitAsync(token);
            await Task.WhenAll(output, errors);
            if (child.ExitCode == 2) throw new McpException("STEP_INSTALLATION_REQUIRED");
            if (child.ExitCode != 0) throw new McpException("STEP_WORKER_FAILED");
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(); }
                catch (InvalidOperationException) when (child.HasExited) { }
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static async Task<string> Import(byte[] input, string digest, string version, CancellationToken caller)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        DirectoryInfo? stage = Directory.CreateTempSubdirectory("MachineMakerStepJob-");
        DirectoryInfo? result = null;
        try
        {
            string job = stage.CreateSubdirectory("job").FullName;
            string scratch = stage.CreateSubdirectory("scratch").FullName;
            string source = Path.Combine(job, "pair.step");
            string export = Path.Combine(job, "export");
            await File.WriteAllBytesAsync(source, input, token);
            await ConvertInChild(job, scratch, version, digest, token);

            // Never rerun the converter to validate an export. Even the Box bytes can change.
            foreach (string dir in new[] { stage.FullName, job, export })
                if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                    throw new McpException("STEP_OUTPUT_INVALID");
            if (Digest(await LocalSnapshot.Read(source, "STEP", token, input.Length)) != digest)
                throw new McpException("STEP_DIGEST_MISMATCH");
            string candidate = Path.Combine(stage.FullName, Manifest);
            File.Move(Path.Combine(export, Manifest), candidate);
            byte[] bytes = await LocalSnapshot.Read(candidate, "STEP_OUTPUT", token);
            var rebuilt = StepWorker.BuildManifest(job, version, digest);
            if (!bytes.AsSpan().SequenceEqual(rebuilt)) throw new McpException("STEP_OUTPUT_INVALID");
            var (nodes, diagnostics, images) = AssemblyTools.CheckStepManifest(bytes);
            token.ThrowIfCancellationRequested();

            // Only verified images and the exact manifest leave staging. Never return logs, STEP or the raw tree.
            result = Directory.CreateTempSubdirectory("MachineMakerStep-");
            foreach (var (name, expected) in images)
            {
                byte[] osd = await LocalSnapshot.Read(Path.Combine(export, name), "STEP_OUTPUT", token);
                if (Digest(osd) != expected) throw new McpException("STEP_OUTPUT_INVALID");
                await File.WriteAllBytesAsync(Path.Combine(result.FullName, name), osd, token);
            }
            string path = Path.Combine(result.FullName, Manifest);
            string pin = Digest(bytes);
            var summary = JsonSerializer.Serialize(new
            {
                manifestPath = path, manifestSha256 = pin, sourceSha256 = digest, temporary = true,
                units = "unknown", nodeCount = nodes, modelCount = images.Count,
                diagnosticCount = diagnostics, geometryChecked = false
            });
            if (Encoding.UTF8.GetByteCount(summary) > 4096) throw new McpException("STEP_RESULT_SIZE");
            await RemoveStage(stage);
            stage = null;
            await File.WriteAllBytesAsync(path, bytes, token);
            token.ThrowIfCancellationRequested();
            images.Add(Manifest, pin);
            Results.Add((result.FullName, images));
            result = null;
            return summary;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        { throw new McpException("STEP_TIMEOUT"); }
        finally
        {
            try { if (stage != null) await RemoveStage(stage); }
            finally { if (result != null) await RemoveStage(result); }
        }
    }

    private static async Task RemoveStage(DirectoryInfo stage)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { stage.Delete(recursive: true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (IOException) when (attempt < 8) { await Task.Delay(100); }
        }
    }

    internal static async Task EndSession()
    {
        await Gate.WaitAsync();
        try
        {
            foreach (var (directory, files) in Results)
            {
                try
                {
                    // After publication preserve any changed files or additions in the session directory.
                    if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) continue;
                    foreach (var (name, hash) in files)
                    {
                        try
                        {
                            string path = AssemblyTools.LocalFile(directory, name);
                            if (Digest(await LocalSnapshot.Read(path, "STEP_OUTPUT", CancellationToken.None)) == hash)
                                File.Delete(path);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or McpException)
                        {
                            // One missing, replaced or locked file must not strand the other snapshots.
                        }
                    }
                    Directory.Delete(directory, recursive: false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or McpException) { }
            }
            Results.Clear();
        }
        finally { Gate.Release(); }
    }
}
