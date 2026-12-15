using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MachineMakerMcp;

// Installation resources are read by name and verified against per-layout hashes.
// The installed Unity 2022 files use format 22 without an embedded type tree.
internal sealed record MillingResources(string Geometry, string Extensions)
{
    internal const string Template = "MillMachine_3d_Z_Tool_YX_Workpiece";
    // The pinned template has one fixed translation, AxisZ/Matrix/TTranslateZ.
    internal const double AxisZOffsetMm = 400;
    private const int MaxBytes = 32 * 1024 * 1024;
    private const string GeometryHash = "946c9a2ee57312ee226b64e0552321fdcd25d3590bcee10485456d71c7d92f7e";
    internal const string ExtensionsHash = "19cb711238dc8ebc66b3a07ba461ed0577beb959246e48889c15c32540ab2690";

    internal sealed record Asset(string Name, string ExpectedSha256, string Status, string? Sha256 = null)
    {
        internal Asset Found(ReadOnlySpan<byte> text)
        {
            if (Status != "missing") return this with { Status = "duplicate", Sha256 = null };
            string hash = Convert.ToHexStringLower(SHA256.HashData(text));
            return this with { Status = hash == ExpectedSha256 ? "verified" : "hash_mismatch", Sha256 = hash };
        }
    }

    internal sealed record Report(string FileStatus, int? ObjectCount, int? TextAssetCount,
        Asset Geometry, Asset Extensions)
    {
        public string Schema => "mm.milling-resources/1";
        public bool ResourcesVerified => Geometry.Status == "verified" && Extensions.Status == "verified";
    }

    private static Report Unchecked(string status) => new(status, null, null,
        new(Template, GeometryHash, "not_checked"), new("MillingMachineExtensions", ExtensionsHash, "not_checked"));

    internal static Report Inspect(string installation)
    {
        if (!Path.IsPathFullyQualified(installation) ||
            Path.GetFullPath(installation).StartsWith(@"\\", StringComparison.Ordinal))
            return Unchecked("invalid_installation");
        try { return Scan(ReadFile(installation), out _); }
        catch (FileNotFoundException) { return Unchecked("missing_file"); }
        catch (DirectoryNotFoundException) { return Unchecked("missing_file"); }
        catch (InvalidDataException) { return Unchecked("invalid_format"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return Unchecked("read_failed"); }
    }

    public static MillingResources Load(string installation) => Parse(ReadFile(installation));

    internal static string LoadKinematicExtensions(string installation)
    {
        Scan(ReadFile(installation), out _, out var extensions);
        return extensions ?? throw Invalid();
    }

    internal static Dictionary<string, string> LoadPinnedTexts(string installation, IReadOnlyDictionary<string, string> expected)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        Scan(ReadFile(installation), out _, out _, expected, result);
        if (result.Count != expected.Count) throw Invalid();
        return result;
    }

    private static byte[] ReadFile(string installation)
    {
        using var file = File.OpenRead(Path.Combine(installation, "MachineMaker_Data", "resources.assets"));
        if (file.Length is < 64 or > MaxBytes) throw Invalid();
        var buffer = new byte[(int)file.Length];
        file.ReadExactly(buffer);
        return buffer;
    }

    private static InvalidDataException Invalid() => new("MILLING_RESOURCES_INVALID");

    internal static MillingResources Parse(ReadOnlySpan<byte> file)
    {
        Scan(file, out var resources);
        return resources ?? throw Invalid();
    }

    internal static Report Scan(ReadOnlySpan<byte> file, out MillingResources? resources) =>
        Scan(file, out resources, out _);

    private static Report Scan(ReadOnlySpan<byte> file, out MillingResources? resources, out string? kinematicExtensions,
        IReadOnlyDictionary<string, string>? expected = null, Dictionary<string, string>? result = null)
    {
        kinematicExtensions = null;
        if (file.Length is < 64 or > MaxBytes || BinaryPrimitives.ReadInt32BigEndian(file[8..]) != 22 ||
            file[16] != 0 || BinaryPrimitives.ReadInt64BigEndian(file[24..]) != file.Length)
            throw Invalid();
        int size = BinaryPrimitives.ReadInt32BigEndian(file[20..]);
        long start = BinaryPrimitives.ReadInt64BigEndian(file[32..]);
        if (size < 10 || start > file.Length || start < 48L + size) throw Invalid();
        var meta = file.Slice(48, size);
        int zero = meta.IndexOf((byte)0);
        if (zero is < 1 or > 64) throw Invalid();
        int pos = zero + 1;
        if (Int(meta, ref pos) != 19 || Take(meta, ref pos, 1)[0] != 0) throw Invalid();
        int count = Int(meta, ref pos);
        if (count is < 1 or > 4096) throw Invalid();
        var types = new int[count];
        for (int i = 0; i < count; i++)
        {
            types[i] = Int(meta, ref pos);
            // Stripped flag, script index, optional MonoBehaviour script ID, type hash.
            Take(meta, ref pos, types[i] == 114 ? 35 : 19);
        }

        var geometry = new Asset(Template, GeometryHash, "missing");
        var extensions = new Asset("MillingMachineExtensions", ExtensionsHash, "missing");
        ReadOnlySpan<byte> geometryBytes = default, extensionBytes = default;
        int textAssets = 0;
        int objects = Int(meta, ref pos);
        if (objects < 2 || objects > (meta.Length - pos) / 24) throw Invalid();
        for (int i = 0; i < objects; i++)
        {
            pos = (pos + 3) & ~3;
            Take(meta, ref pos, 8); // path ID
            long offset = BinaryPrimitives.ReadInt64LittleEndian(Take(meta, ref pos, 8));
            int length = Int(meta, ref pos);
            int index = Int(meta, ref pos);
            if ((uint)index >= types.Length || length < 0 || offset < 0 ||
                offset > file.Length - start - length) throw Invalid();
            if (types[index] != 49) continue;
            textAssets++;
            var item = file.Slice((int)(start + offset), length);
            int cursor = 0;
            int nameLength = Int(item, ref cursor);
            var name = Take(item, ref cursor, nameLength);
            bool isGeometry = name.SequenceEqual("MillMachine_3d_Z_Tool_YX_Workpiece"u8);
            bool isExtension = name.SequenceEqual("MillingMachineExtensions"u8);
            string? key = expected != null && name.Length <= 256 ? Encoding.UTF8.GetString(name) : null;
            if (!isGeometry && !isExtension && (key == null || !expected!.ContainsKey(key))) continue;
            cursor = (cursor + 3) & ~3;
            int textLength = Int(item, ref cursor);
            var text = Take(item, ref cursor, textLength);
            if (key != null && expected!.TryGetValue(key, out string? hash) &&
                (Convert.ToHexStringLower(SHA256.HashData(text)) != hash ||
                 !result!.TryAdd(key, new UTF8Encoding(false, true).GetString(text)))) throw Invalid();
            if (!isGeometry && !isExtension) continue;
            if (isGeometry)
            {
                geometry = geometry.Found(text);
                geometryBytes = text;
            }
            else
            {
                extensions = extensions.Found(text);
                extensionBytes = text;
            }
        }
        var report = new Report("parsed", objects, textAssets, geometry, extensions);
        kinematicExtensions = extensions.Status == "verified" ? Encoding.UTF8.GetString(extensionBytes) : null;
        resources = report.ResourcesVerified
            ? new(Encoding.UTF8.GetString(geometryBytes), kinematicExtensions!)
            : null;
        return report;
    }

    private static int Int(ReadOnlySpan<byte> bytes, ref int pos) =>
        BinaryPrimitives.ReadInt32LittleEndian(Take(bytes, ref pos, 4));

    private static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> bytes, scoped ref int pos, int count)
    {
        if (count < 0 || pos < 0 || pos > bytes.Length - count) throw Invalid();
        var result = bytes.Slice(pos, count);
        pos += count;
        return result;
    }
}
