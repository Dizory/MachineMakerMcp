using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Snapshot a single small file. Callers constrain the location and interpret the same bytes they hash.
internal static class LocalSnapshot
{
    private const int Limit = 4 * 1024 * 1024;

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
