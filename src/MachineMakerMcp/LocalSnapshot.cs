using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Snapshot a single small file. Callers constrain the location and interpret the same bytes they hash.
internal static class LocalSnapshot
{
    private const int Limit = 4 * 1024 * 1024;

    // Validate a prospective local path without looking up drives or opening any files.
    internal static string[] PathParts(string path, string error)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(path) || path.Length < 4 ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('/' or '\\'))
            throw new McpException(error);

        var parts = path[3..].Split('/', '\\');
        if (parts.Any(p => p.Length is 0 or > 255 || p.EndsWith('.') || p.EndsWith(' ') ||
            p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Regex.IsMatch(p, @"\A(?:con|prn|aux|nul|conin\$|conout\$|(?:com|lpt)[0-9¹²³]) *(?:\.|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            throw new McpException(error);
        return parts;
    }

    internal static string LocalPath(string path, string error)
    {
        var parts = PathParts(path, error);
        string root = path[..2] + "\\";
        if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new McpException(error);
        try { return AssemblyTools.LocalFile(root, string.Join('/', parts)); }
        catch (McpException ex) when (ex.Message == "MODEL_LINK") { throw new McpException(error); }
    }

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

    internal static async Task<byte[]> Read(string path, string code, CancellationToken token, int limit = Limit)
    {
        byte[] bytes;
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new McpException(code + "_PATH");
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // FileStandardInfo = 1. Check the opened file, including NTFS hard links.
            if (!OperatingSystem.IsWindows() ||
                !GetFileInformationByHandleEx(stream.SafeFileHandle, 1, out var info, Marshal.SizeOf<FileStandardInfo>()))
                throw new McpException(code + "_READ_FAILED");
            if (info.NumberOfLinks != 1 || info.Directory != 0 || File.GetAttributes(stream.SafeFileHandle)
                .HasFlag(FileAttributes.ReparsePoint)) throw new McpException(code + "_PATH");
            long length = stream.Length;
            if (length > limit) throw new McpException(code + "_TOO_LARGE");
            bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes, token);
            if (stream.ReadByte() != -1) throw new McpException(code + "_READ_FAILED");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new McpException(code + "_NOT_FOUND");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new McpException(code + "_READ_FAILED");
        }
        return bytes;
    }
}
