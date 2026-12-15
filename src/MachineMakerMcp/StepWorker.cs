using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using ModelContextProtocol;

namespace MachineMakerMcp;

// OSDMaker keeps global state. Process exactly one private job before exiting.
internal static class StepWorker
{
    internal const string Pair = "ba441a7c8096fdaf5e0a82a1860688ba11be547af091eb50131e10b2ef5db2e0";
    private const string PairCm = "a9d85e3bbdb4fc190ef883058bfea3fdd08f1b7519cc421fb61e348d92c6fa59";
    private const string PairM = "20d1aebcb24b5ae5657fd4c8c1f5d0884e65dacff328edc54a8474dcfc1577a8";
    private const string TwinCD = "8bae99c6ddae43a9904cf45b4a56e4a44ee44e2850f580bfe159c07ef1dff4fa";
    private const string TwinDC = "4c2e763240e47b81ec93aa621cd5a10544b3a0da5eac1bced3114508ffd57a54";
    private const string TwinCmCD = "e088ee606236ea1990f43f3464501fc15abfb0b926cfbfed15f976d665c1341b";
    private const string TwinCmDC = "1a283b28d2d2c5eb35e860b5f292cc289e6ae455ab4133ecf381f029a7aabdc3";
    private const string TwinMCD = "eaf65756e92a8ba264f21d8788e24e7488acdd56833e1ced542ca8c157268b39";
    private const string TwinMDC = "cdb20163ceb01925551fb6540a75172deaa09e61ff55f5a36f17a0dfab0a04b0";
    internal const int SourceLimit = 4998;
    internal const int GeneralSourceLimit = 64 * 1024 * 1024;
    internal const int ImageLimit = 32 * 1024 * 1024;
    private const long TotalImageLimit = 256L * 1024 * 1024;
    private const int FileLimit = 4 * 1024 * 1024;
    private const int LogLimit = 65_536;
    private const uint SearchUserDirectories = 0x400;
    private const uint SearchSystem32 = 0x800;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly HashSet<string> LogNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "(LogSTEP).txt", "LogSTEP.txt", "pair.step(LogSTEP).txt", "pair(LogSTEP).txt",
        "pair.step (LogSTEP).txt", "pair (LogSTEP).txt"
    };

    private static (int Length, int Models, int Nodes19, int Nodes20, string? Profile) Fixture(string digest) => digest switch
    {
        Pair => (3757, 2, 4, 6, "Pair-mm"),
        PairCm => (3757, 2, 4, 6, "Pair-cm"),
        PairM => (3751, 2, 4, 6, "Pair-m"),
        TwinCD => (SourceLimit, 4, 10, 14, "Twin-CD-mm"),
        TwinDC => (SourceLimit, 4, 10, 14, "Twin-DC-mm"),
        TwinCmCD => (SourceLimit, 4, 10, 14, "Twin-CD-cm"),
        TwinCmDC => (SourceLimit, 4, 10, 14, "Twin-DC-cm"),
        TwinMCD => (4992, 4, 10, 14, "Twin-CD-m"),
        TwinMDC => (4992, 4, 10, 14, "Twin-DC-m"),
        _ => default
    };

    internal static string? Profile(string digest, int length)
    {
        var fixture = Fixture(digest);
        return fixture.Length == length ? fixture.Profile : null;
    }

    internal static bool Supports(string digest, int length) => Profile(digest, length) != null;

    internal static bool IsMillimeterTwin(string digest) => digest is TwinCD or TwinDC;

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static (int Models, int Nodes) Shape(string version, string digest)
    {
        var (length, models, nodes19, nodes20, _) = Fixture(digest);
        if (length == 0)
            throw new InvalidDataException();
        return version switch
        {
            "19" => (models, nodes19),
            "20" => (models, nodes20),
            _ => throw new InvalidDataException()
        };
    }

    internal static int Run(string version, string sourceSha256, bool general = false)
    {
        string? pin = version switch
        {
            "19" => "e08f4e42c557abc2c617a7528f4bf90f1253f0b0491643ff55a94725a7750464",
            "20" => "6900fe005708f90c386913ada85b12996ca0535198179a02aa8deb219fe21a00",
            _ => null
        };
        if (pin == null || !OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return 2;

        try
        {
            string job = Environment.CurrentDirectory;
            string input = VerifySource(job, sourceSha256, general);
            if (Directory.EnumerateFileSystemEntries(job).Take(2).SingleOrDefault() != input)
                return 1;

            string output = Path.Combine(job, "export");
            if (!ConvertStep(version, pin, input, output))
                return 2;

            VerifySource(job, sourceSha256, general);
            byte[] manifest = BuildManifest(job, version, sourceSha256, general);
            using var file = new FileStream(Path.Combine(output, "pair.mm.json"), FileMode.CreateNew, FileAccess.Write);
            file.Write(manifest);
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return 1;
        }
    }

    private static string VerifySource(string job, string expectedDigest, bool general)
    {
        int length = general ? GeneralSourceLimit : Fixture(expectedDigest).Length;
        if (length == 0)
            throw new InvalidDataException();
        string path = LocalSnapshot.LocalPath(Path.Combine(job, "pair.step"), "STEP_PATH");
        byte[] source = Read(path, length);
        if ((!general && source.Length != length) || Digest(source) != expectedDigest ||
            (general && StepPart21.Inspect(source, CancellationToken.None).EntityRecords == 0))
            throw new InvalidDataException();
        return path;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void Start(int tolerance);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int Load([MarshalAs(UnmanagedType.LPWStr)] string path);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int Export([MarshalAs(UnmanagedType.LPWStr)] string directory,
        [MarshalAs(UnmanagedType.LPWStr)] string id, byte simplified);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void Stop();

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileStandardInfo info, int size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern bool SetDefaultDllDirectories(uint paths);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint AddDllDirectory(string path);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern bool RemoveDllDirectory(nint cookie);

    private static FileStream LockConverter(string dll, string pin)
    {
        var stream = File.OpenRead(dll);
        try
        {
            // FileStandardInfo = 1. Keep this same handle open while the converter runs.
            if (!GetFileInformationByHandleEx(stream.SafeFileHandle, 1, out var info, Marshal.SizeOf<FileStandardInfo>()) ||
                info.NumberOfLinks != 1 || info.Directory != 0 || info.DeletePending != 0 ||
                info.EndOfFile is <= 0 or > 32 * 1024 * 1024 ||
                (File.GetAttributes(stream.SafeFileHandle) & FileAttributes.ReparsePoint) != 0 ||
                Convert.ToHexStringLower(SHA256.HashData(stream)) != pin)
                throw new InvalidDataException();
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static bool ConvertStep(string version, string pin, string input, string output)
    {
        FileStream locked;
        string dll;
        try
        {
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            dll = LocalSnapshot.LocalPath(Path.Combine(programData, "Sprut Technology", "SprutCAM",
                "Version " + version, "MachineMaker", "OSDMaker", "bin", "OSDMaker.dll"), "STEP_PATH");
            locked = LockConverter(dll, pin);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or McpException)
        {
            return false;
        }

        using (locked)
        {
            string bin = Path.GetDirectoryName(dll)!;
            Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + Environment.SystemDirectory);
            // Constrain unqualified loads made later by the native converter as well.
            if (!SetDefaultDllDirectories(SearchUserDirectories | SearchSystem32))
                return false;
            nint cookie = AddDllDirectory(bin);
            if (cookie == 0)
                return false;
            try
            {
                nint module;
                try
                {
                    module = NativeLibrary.Load(dll, typeof(StepWorker).Assembly,
                        DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
                }
                catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
                {
                    return false;
                }

                try
                {
                    T Bind<T>(string name) where T : Delegate =>
                        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
                    var start = Bind<Start>("Initialize");
                    var load = Bind<Load>("Load");
                    var export = Bind<Export>("ConvertToExplorer");
                    var stop = Bind<Stop>("Finalize");
                    Directory.CreateDirectory(output);
                    start(0);
                    try
                    {
                        // Load requires the private STEP snapshot's read handle to be closed.
                        if (load(input) == 0 || export(output, "", 0) == 0)
                            throw new InvalidDataException();
                    }
                    finally
                    {
                        stop();
                    }
                    return true;
                }
                catch (EntryPointNotFoundException)
                {
                    return false;
                }
                finally
                {
                    NativeLibrary.Free(module);
                }
            }
            finally
            {
                RemoveDllDirectory(cookie);
            }
        }
    }

    internal static byte[] BuildManifest(string job, string version, string sourceSha256, bool general = false)
    {
        var (modelCount, nodeCount) = general ? (256, 4096) : Shape(version, sourceSha256);
        // Both callers verify the private source before rebuilding the manifest.
        string source = LocalSnapshot.LocalPath(Path.Combine(job, "pair.step"), "STEP_PATH");
        var root = new DirectoryInfo(Path.GetDirectoryName(source)!);
        var output = new DirectoryInfo(Path.Combine(root.FullName, "export"));
        var models = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
        var logs = new List<(int Order, FileInfo File)>();
        FileInfo? tree = null;
        foreach (var directory in new[] { root, output })
        {
            bool isRoot = directory == root;
            var logNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException();
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException();
                if (isRoot && item is DirectoryInfo && item.Name == "export")
                    continue;
                if (item is not FileInfo file)
                    throw new InvalidDataException();
                if (isRoot && file.Name == "pair.step")
                    continue;
                if (LogNames.Contains(file.Name) && logNames.Add(file.Name))
                    logs.Add((isRoot ? 0 : 1, file));
                else if (!isRoot && tree == null && file.Name == "pair.step.JSON")
                    tree = file;
                else if (!isRoot && models.Count < modelCount && Regex.IsMatch(file.Name, @"\A[0-9a-f]{32}\.OSD\z"))
                    models.Add(file.Name, file);
                else
                    throw new InvalidDataException();
            }
        }

        if (tree == null || models.Count == 0 || (!general && models.Count != modelCount))
            throw new InvalidDataException();
        if (general && models.Values.Sum(f => f.Length) > TotalImageLimit)
            throw new InvalidDataException();

        string jsonText = StrictUtf8.GetString(Read(tree.FullName));
        using var json = JsonDocument.Parse(StripBom(jsonText),
            new JsonDocumentOptions { MaxDepth = general ? 96 : 16, AllowDuplicateProperties = false });
        var nodes = new List<object>(nodeCount);
        var orderedModels = new List<FileInfo>(modelCount);
        void Visit(JsonElement entry, string id, string? parent)
        {
            if (nodes.Count >= nodeCount || entry.ValueKind != JsonValueKind.Object ||
                entry.EnumerateObject().Any(p => p.Name is not ("Name" or "Model" or "Items")))
                throw new InvalidDataException();
            string? name = entry.GetProperty("Name").GetString();
            string? model = entry.GetProperty("Model").GetString();
            if (string.IsNullOrEmpty(model))
                model = null;
            else
            {
                // Match Model against enumerated names before opening any OSD.
                if (!models.Remove(model, out var file))
                    throw new InvalidDataException();
                orderedModels.Add(file);
            }
            nodes.Add(new { id, parent, name, model });
            var children = entry.GetProperty("Items");
            if (children.ValueKind == JsonValueKind.String && children.GetString() == "")
                return;
            int index = 0;
            foreach (var child in children.EnumerateArray())
                Visit(child, $"{id}/Items/{index++}", id);
        }

        Visit(json.RootElement, "", null);
        if (models.Count != 0 || (!general && nodes.Count != nodeCount))
            throw new InvalidDataException();
        var diagnostics = new List<object>();
        foreach (var (_, file) in logs.OrderBy(log => log.Order)
                     .ThenBy(log => log.File.Name, StringComparer.OrdinalIgnoreCase))
            CollectErrors(file, diagnostics);
        var assets = orderedModels.Select(file => new
        {
            path = file.Name,
            sha256 = Digest(Read(file.FullName, general ? ImageLimit : FileLimit)),
            ch = "not_requested"
        }).ToArray();
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
            new { schema = "mm.assembly/1", units = "unknown", nodes, models = assets, diagnostics });
        if (manifest.Length > FileLimit)
            throw new InvalidDataException();
        return manifest;
    }

    private static byte[] Read(string path, int limit = FileLimit) =>
        LocalSnapshot.Read(path, "STEP", CancellationToken.None, limit).GetAwaiter().GetResult();

    private static string StripBom(string text) => text.StartsWith('\uFEFF') ? text[1..] : text;

    private static void CollectErrors(FileInfo log, List<object> diagnostics)
    {
        byte[] bytes = Read(log.FullName);
        string text;
        try
        {
            text = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            text = CodePagesEncodingProvider.Instance.GetEncoding(1251)!.GetString(bytes);
        }

        text = StripBom(text);
        int line = 1;
        // Match the probe's line boundaries, including a single line ending for CRLF.
        for (int i = 0; i < text.Length; line++)
        {
            if (text.AsSpan(i).StartsWith("ERR:", StringComparison.Ordinal))
            {
                if (diagnostics.Count >= LogLimit)
                    throw new InvalidDataException();
                diagnostics.Add(new { code = "converter_error", line });
            }
            int end = text.AsSpan(i).IndexOfAny("\n\r\v\f\u001c\u001d\u001e\u0085\u2028\u2029");
            if (end < 0)
                break;
            i += end + 1;
            if (text[i - 1] == '\r' && i < text.Length && text[i] == '\n')
                i++;
        }
    }
}
