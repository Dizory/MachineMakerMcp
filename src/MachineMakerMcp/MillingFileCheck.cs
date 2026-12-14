using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class MillingFileCheck
{
    private const string Format = "FILES_FORMAT";
    private const string Unsafe = "FILES_UNSAFE_PATH";
    private const string ReadError = "FILES_READ_FAILED";
    private static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    internal static MillingInventory Parse(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(input.GetRawText()) > 65536)
            throw new McpException(Format);
        MillingInventory inventory;
        try { inventory = input.Deserialize<MillingInventory>(Strict) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException(Format); }
        if (inventory.Schema != MillingInventory.Version || inventory.Files.Length is < 2 or > 66)
            throw new McpException(Format);
        string? id = null;
        bool card = false;
        int count = 0;
        foreach (var row in inventory.Files)
        {
            if (row == null) throw new McpException(Format);
            if (MillingInventory.IsImage(row.Path)) count++;
            else if (row.Path == MillingCard.Output) card = true;
            else if (Regex.IsMatch(row.Path, @"\AMM_[a-f0-9]{32}\.xml\z")) id = row.Path[..^4];
            else throw new McpException(Unsafe);
        }
        if (id == null || !inventory.ValidFor(id, count, card)) throw new McpException(Format);
        return inventory;
    }

    // For extra files and size mismatches, inspect link names without opening a content stream.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileNameW(string name, uint flags, ref uint length, [Out] char[] buffer);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextFileNameW(IntPtr handle, ref uint length, [Out] char[] buffer);
    [DllImport("kernel32.dll")]
    private static extern bool FindClose(IntPtr handle);

    private static void CheckLinks(FileInfo file, char[] names)
    {
        uint length = (uint)names.Length;
        var handle = FindFirstFileNameW(file.FullName, 0, ref length, names);
        if (handle == -1) throw new McpException(ReadError);
        try
        {
            length = (uint)names.Length;
            if (FindNextFileNameW(handle, ref length, names)) throw new McpException(Unsafe);
            if (Marshal.GetLastPInvokeError() != 38) throw new McpException(ReadError); // ERROR_HANDLE_EOF
        }
        finally { FindClose(handle); }
    }

    private static Dictionary<string, FileInfo> Enumerate(string folder, CancellationToken token)
    {
        var actual = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        void Scan(DirectoryInfo directory, string prefix)
        {
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new McpException(Unsafe);
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new McpException(Unsafe);
                if (prefix == "" && item is DirectoryInfo images && item.Name == "Images")
                {
                    Scan(images, "Images/");
                    continue;
                }
                string key = prefix + item.Name;
                if (item is not FileInfo file || !names.Add(key) || key.Length > 270 ||
                    item.Name.EndsWith('.') || item.Name.EndsWith(' ') || item.Name.Any(char.IsControl) ||
                    item.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new McpException(Unsafe);
                if (actual.Count == 256) throw new McpException("FILES_LIMIT");
                actual.Add(key, file);
            }
        }
        Scan(new DirectoryInfo(folder), "");
        return actual;
    }

    internal sealed record Result(bool Matches, string[] Missing, string[] Changed, string[] Extra)
    {
        public string Schema => "mm.milling-files-check/1";
        public bool AuthenticityChecked => false;
        public bool CamVerified => false;
        public bool MotionChecked => false;
        public bool ChChecked => false;
    }

    internal static async Task<Result> Compare(string path, JsonElement inventory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var expected = Parse(inventory).Files.ToDictionary(row => row.Path, StringComparer.Ordinal);
        try
        {
            string folder = LocalSnapshot.LocalPath(Path.TrimEndingDirectorySeparator(path), Unsafe);
            var actual = Enumerate(folder, token);
            var missing = expected.Keys.Except(actual.Keys).Order(StringComparer.Ordinal).ToArray();
            var extra = actual.Keys.Except(expected.Keys).Order(StringComparer.Ordinal).ToArray();
            var changed = new SortedSet<string>(StringComparer.Ordinal);
            var drive = new DriveInfo(Path.GetPathRoot(folder)!);
            bool supportsLinks = drive.DriveFormat is not ("FAT" or "FAT32" or "exFAT");
            char[]? names = null;
            foreach (var (key, file) in actual)
            {
                token.ThrowIfCancellationRequested();
                if (!expected.TryGetValue(key, out var row) || file.Length != row.Size)
                {
                    if (supportsLinks) CheckLinks(file, names ??= new char[32768]);
                    if (row != null) changed.Add(key);
                    continue;
                }
                // Read only approved paths with the planned size. No XML parser or MachineCore.
                var local = LocalSnapshot.LocalPath(file.FullName, Unsafe);
                var data = await LocalSnapshot.Read(local, "FILES", token, row.Size);
                if (data.Length != row.Size) throw new McpException("FILES_CHANGED_DURING_READ");
                if (Convert.ToHexStringLower(SHA256.HashData(data)) != row.Sha256) changed.Add(key);
            }
            return new(missing.Length + changed.Count + extra.Length == 0, missing, [.. changed], extra);
        }
        catch (McpException ex) when (ex.Message == "FILES_PATH") { throw new McpException(Unsafe); }
        catch (McpException ex) when (ex.Message is "FILES_TOO_LARGE" or "FILES_NOT_FOUND")
        {
            throw new McpException("FILES_CHANGED_DURING_READ");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new McpException("FILES_NOT_FOUND");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new McpException(ReadError);
        }
    }
}
