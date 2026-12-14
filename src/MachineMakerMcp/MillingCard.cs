using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

internal sealed record MillingCard(byte[] Bytes, string Sha256, int Width, int Height)
{
    internal const string Output = "Preview.bmp";
    internal const string Description =
        "Необязательная карточка {image,sha256}. Имя одного BMP рядом с манифестом и 64 строчных знака SHA-256. " +
        "Без сжатия, 24 бита, до 2048 × 2048 и 4 МиБ. Выход Preview.bmp, группа Milling.";

    internal static bool IsError(string code) => code is "CARD_FORMAT" or "CARD_PATH" or "CARD_NOT_FOUND"
        or "CARD_READ_FAILED" or "CARD_TOO_LARGE" or "CARD_DIGEST_MISMATCH" or "CARD_BMP_INVALID"
        or "CARD_READBACK_FAILED";

    private const int Limit = 4 * 1024 * 1024;

    // Nullable binding alone loses the distinction between an omitted argument and JSON null.
    internal static JsonElement Argument(JsonElement? card, RequestContext<CallToolRequestParams>? context) =>
        context?.Params?.Arguments?.TryGetValue("card", out var raw) == true ? raw : card.GetValueOrDefault();

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileStandardInfo info, int size);

    private static (string Name, string Digest) Parse(JsonElement card)
    {
        if (card.ValueKind != JsonValueKind.Object || card.EnumerateObject().Count() != 2 ||
            !card.TryGetProperty("image", out var image) || image.ValueKind != JsonValueKind.String ||
            !card.TryGetProperty("sha256", out var hash) || hash.ValueKind != JsonValueKind.String)
            throw new McpException("CARD_FORMAT");
        string name = image.GetString()!, digest = hash.GetString()!;
        if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigitLower))
            throw new McpException("CARD_FORMAT");
        if (name.Length is < 5 or > 255 || name[0] is ' ' or '.' ||
            !name.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('\\') || name.Contains(':') ||
            name.Any(char.IsControl) ||
            Regex.IsMatch(name, @"\A(?:con|prn|aux|nul|conin\$|conout\$|(?:com|lpt)[0-9¹²³]) *\.",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new McpException("CARD_PATH");
        return (name, digest);
    }

    internal static async Task<MillingCard> Read(string manifest, JsonElement card, CancellationToken token)
    {
        var (name, digest) = Parse(card);
        var folder = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        string path = Path.Combine(folder, name);
        byte[] bytes;
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new McpException("CARD_PATH");
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // FileStandardInfo = 1. Check the opened file, including NTFS hard links.
            if (!OperatingSystem.IsWindows() ||
                !GetFileInformationByHandleEx(stream.SafeFileHandle, 1, out var info, Marshal.SizeOf<FileStandardInfo>()))
                throw new McpException("CARD_READ_FAILED");
            if (info.NumberOfLinks != 1 || info.Directory != 0 || File.GetAttributes(stream.SafeFileHandle)
                .HasFlag(FileAttributes.ReparsePoint)) throw new McpException("CARD_PATH");
            long length = stream.Length;
            if (length > Limit) throw new McpException("CARD_TOO_LARGE");
            bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes, token);
            if (stream.ReadByte() != -1) throw new McpException("CARD_READ_FAILED");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new McpException("CARD_NOT_FOUND");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new McpException("CARD_READ_FAILED");
        }
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != digest)
            throw new McpException("CARD_DIGEST_MISMATCH");
        var (width, height) = Dimensions(bytes);
        return new(bytes, digest, width, height);
    }

    internal static (int Width, int Height) Dimensions(ReadOnlySpan<byte> b)
    {
        static int Int(ReadOnlySpan<byte> data, int index) => BinaryPrimitives.ReadInt32LittleEndian(data[index..]);
        if (b.Length < 54 || !b[..2].SequenceEqual("BM"u8) || Int(b, 2) != b.Length ||
            Int(b, 6) != 0 || Int(b, 10) != 54 || Int(b, 14) != 40 ||
            BinaryPrimitives.ReadUInt16LittleEndian(b[26..]) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(b[28..]) != 24 ||
            Int(b, 30) != 0 || Int(b, 46) != 0 || Int(b, 50) != 0)
            throw new McpException("CARD_BMP_INVALID");
        int w = Int(b, 18), h = Int(b, 22);
        if (w is < 1 or > 2048 || h is < 1 or > 2048) throw new McpException("CARD_BMP_INVALID");
        int raster = ((3 * w + 3) & ~3) * h;
        if (54 + raster != b.Length || (Int(b, 34) != 0 && Int(b, 34) != raster))
            throw new McpException("CARD_BMP_INVALID");
        return (w, h);
    }
}
