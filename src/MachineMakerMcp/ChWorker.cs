using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class ChWorker
{
    internal sealed record Job(byte[] Osd, int Preset = LowPreset);

    internal const string InstallationError = "CH_INSTALLATION_UNSUPPORTED";
    internal const string InputError = "CH_INPUT_INVALID";
    internal const string GenerationError = "CH_GENERATION_FAILED";

    private const int JsonLimit = 24 * 1024 * 1024;
    internal const int OsdLimit = 16 * 1024 * 1024;
    internal const int ChLimit = 8 * 1024 * 1024;
    private const int OutputPathChars = 32767;
    private const int LowPreset = 1;
    private const uint SearchSystem32 = 0x800;
    private const string MakerDigest = "24ae439b4bdc290c3fc64792f50ac69ff8883e980fa255fb568412dde187bb55";
    private const string Vhacd19Digest = "4136e36ddf707110b2d6d990ebf488fa56e4065e405c4ccf1045655ec276a3e2";
    private const string Vhacd20Digest = "a1aaa6d78be3d509247b0769a90ae287cb36289de482bc86107e0ea12c978078";
    // Another signed Sprut-Technology build distributed with MachineMaker 20.
    private const string Vhacd20AlternateDigest = "9e4561013afb98c3fb2c4615bc48bf2615e3c1722dde40188c9f81e2ae596fec";

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool Decompose([MarshalAs(UnmanagedType.LPWStr)] string osdPath, int preset,
        [Out] StringBuilder outputPath, int outputPathChars);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDefaultDllDirectories(uint paths);

    internal static async Task Run()
    {
        var job = await ReadInput();
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new InvalidDataException(InstallationError);

        byte[] ch;
        try
        {
            ch = await Generate(job.Osd, job.Preset);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or McpException)
        {
            throw new InvalidDataException(GenerationError, ex);
        }
        Console.WriteLine(JsonSerializer.Serialize(ch));
    }

    private static async Task<Job> ReadInput()
    {
        try
        {
            var input = new byte[JsonLimit + 1];
            using var standardInput = Console.OpenStandardInput();
            int count = await standardInput.ReadAtLeastAsync(input, input.Length, throwOnEndOfStream: false);
            if (count > JsonLimit) throw new InvalidDataException(InputError);
            var job = JsonSerializer.Deserialize<Job>(input.AsSpan(0, count));
            if (job?.Osd is not { Length: > 0 and <= OsdLimit } osd || job.Preset is not (LowPreset or 2))
                throw new InvalidDataException(InputError);
            SwissHulls.ValidateOsd(osd, CancellationToken.None);
            return job;
        }
        catch (Exception ex) when (ex is IOException or JsonException or FormatException or ArgumentException
            or InvalidDataException or McpException)
        {
            throw new InvalidDataException(InputError, ex);
        }
    }

    private static async Task<byte[]> Generate(byte[] osd, int preset)
    {
        var workspace = Directory.CreateTempSubdirectory("MM-CH-");
        string previousDirectory = Environment.CurrentDirectory;
        try
        {
            string input = Path.Combine(workspace.FullName, "part.osd");
            await using (var stream = new FileStream(input, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await stream.WriteAsync(osd);

            Environment.CurrentDirectory = workspace.FullName;
            Environment.SetEnvironmentVariable("TMP", workspace.FullName);
            Environment.SetEnvironmentVariable("TMPDIR", workspace.FullName);
            Environment.SetEnvironmentVariable("PATH", Environment.SystemDirectory);
            string output = Build(input, preset);

            string outputPath = Path.GetFullPath(output);
            if (!Path.IsPathFullyQualified(output) ||
                !string.Equals(Path.GetDirectoryName(outputPath), workspace.FullName, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetExtension(outputPath).Equals(".ch", StringComparison.OrdinalIgnoreCase) ||
                File.GetAttributes(workspace.FullName).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException(GenerationError);

            var saved = await LocalSnapshot.Read(input, "CH", CancellationToken.None, OsdLimit);
            if (!saved.AsSpan().SequenceEqual(osd))
                throw new InvalidDataException(GenerationError);
            var ch = await LocalSnapshot.Read(outputPath, "CH", CancellationToken.None, ChLimit);
            if (ch.Length == 0) throw new InvalidDataException(GenerationError);
            return ch;
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            if (Directory.Exists(workspace.FullName) &&
                !File.GetAttributes(workspace.FullName).HasFlag(FileAttributes.ReparsePoint))
                workspace.Delete(recursive: true);
        }
    }

    private static string Build(string input, int preset)
    {
        FileStream? makerLock = null;
        FileStream? vhacdLock = null;
        nint maker = 0;
        nint vhacd = 0;
        try
        {
            Decompose decompose;
            try
            {
                if (!Path.IsPathFullyQualified(MachineTools.Root) || !SetDefaultDllDirectories(SearchSystem32))
                    throw new InvalidDataException(InstallationError);
                string folder = Path.Combine(MachineTools.Root, "CHMaker");
                string makerPath = LocalSnapshot.LocalPath(Path.Combine(folder, "CHMaker.dll"), InstallationError);
                string vhacdPath = LocalSnapshot.LocalPath(Path.Combine(folder, "VHACD_Flat.dll"), InstallationError);
                makerLock = LockLibrary(makerPath, MakerDigest);
                vhacdLock = LockLibrary(vhacdPath, Vhacd19Digest, Vhacd20Digest, Vhacd20AlternateDigest);

                // Preload the verified dependency for any unqualified load by CHMaker.
                var assembly = typeof(ChWorker).Assembly;
                vhacd = NativeLibrary.Load(vhacdPath, assembly, DllImportSearchPath.System32);
                maker = NativeLibrary.Load(makerPath, assembly, DllImportSearchPath.System32);
                decompose = Marshal.GetDelegateForFunctionPointer<Decompose>(
                    NativeLibrary.GetExport(maker, "ConvexDecomposeMeshFromOSDFile"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or McpException
                or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or ArgumentException)
            {
                throw new InvalidDataException(InstallationError, ex);
            }

            var output = new StringBuilder(OutputPathChars);
            if (!decompose(input, preset, output, OutputPathChars) || output.Length == 0)
                throw new InvalidDataException(GenerationError);
            return output.ToString();
        }
        finally
        {
            if (maker != 0) NativeLibrary.Free(maker);
            if (vhacd != 0) NativeLibrary.Free(vhacd);
            makerLock?.Dispose();
            vhacdLock?.Dispose();
        }
    }

    private static FileStream LockLibrary(string path, params string[] digests)
    {
        var stream = File.OpenRead(path);
        try
        {
            if (stream.Length is <= 0 or > 32 * 1024 * 1024 ||
                File.GetAttributes(stream.SafeFileHandle).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException(InstallationError);
            string actual = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (!digests.Contains(actual, StringComparer.Ordinal))
                throw new InvalidDataException(InstallationError);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}
