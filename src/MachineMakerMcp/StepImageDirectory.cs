using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace MachineMakerMcp;

// Keep file identities, not open handles. Callers may move or edit their copies during the session.
internal sealed class StepImageDirectory
{
    private readonly record struct Identity(ulong Volume, Guid Id);
    private readonly Dictionary<string, (Identity File, int Length, string Hash)> files = new(StringComparer.Ordinal);
    private readonly Identity directory;
    internal string Path { get; }

    private StepImageDirectory(string path, Identity identity) => (Path, directory) = (path, identity);

    internal static StepImageDirectory Create(bool facets = false) =>
        CreatePrivate(facets ? "MachineMakerFacetImages-" : "MachineMakerSwissImages-");

    internal static StepImageDirectory CreateKinematicDraft() => CreatePrivate("MachineMakerKinematics-");

    private static StepImageDirectory CreatePrivate(string prefix)
    {
        string path = Directory.CreateTempSubdirectory(prefix).FullName;
        using var handle = Open(path, folder: true);
        return new(path, Identify(handle, folder: true));
    }

    internal StepImageDirectory CreateImagesFolder() => CreateChild("Images");

    internal StepImageDirectory CreateChild(string name)
    {
        if (name is not ("Images" or "B" or "B1" or "B2")) throw new InvalidDataException();
        using var parent = Open(Path, folder: true);
        if (Identify(parent, folder: true) != directory) throw new InvalidDataException();
        string path = System.IO.Path.Combine(Path, name);
        var folder = new DirectoryInfo(path);
        if (folder.Exists) throw new InvalidDataException();
        folder.Create();
        using var handle = Open(path, folder: true);
        return new(path, Identify(handle, folder: true));
    }

    internal void Write(string name, byte[] bytes, string hash)
    {
        if (System.IO.Path.GetFileName(name) != name) throw new InvalidDataException();
        using var parent = Open(Path, folder: true);
        if (Identify(parent, folder: true) != directory) throw new InvalidDataException();
        using var file = new FileStream(System.IO.Path.Combine(Path, name), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None);
        files.Add(name, (Identify(file.SafeFileHandle, folder: false), bytes.Length, hash));
        file.Write(bytes);
    }

    internal void Cleanup()
    {
        try
        {
            using var parent = Open(Path, folder: true);
            if (Identify(parent, folder: true) != directory) return;
            foreach (var (name, expected) in files)
            {
                try
                {
                    using var file = Open(System.IO.Path.Combine(Path, name), folder: false);
                    if (Identify(file, folder: false) != expected.File ||
                        RandomAccess.GetLength(file) != expected.Length) continue;
                    using var stream = new FileStream(file, FileAccess.Read);
                    if (Convert.ToHexStringLower(SHA256.HashData(stream)) == expected.Hash)
                        MarkForDeletion(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                { /* Preserve locked or replaced files and continue with their neighbours. */ }
            }
            MarkForDeletion(parent); // Windows refuses to delete a nonempty directory.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { /* The output may have moved. Never follow it. */ }
    }

    // Open the entry itself. Deny concurrent writes and renames while comparing and deleting each file.
    private static SafeFileHandle Open(string path, bool folder) =>
        CreateFileW(path, 0x80000000u | 0x10000u, folder ? FileShare.ReadWrite : FileShare.Read,
            0, FileMode.Open, 0x00200000u | (folder ? 0x02000000u : 0u), 0);

    private static Identity Identify(SafeFileHandle handle, bool folder)
    {
        if (handle.IsInvalid ||
            (File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) !=
                (folder ? FileAttributes.Directory : 0) ||
            !GetFileInformationByHandleEx(handle, 18, out FileIdInfo info, Marshal.SizeOf<FileIdInfo>()) ||
            info.Id == Guid.Empty ||
            (!folder && (!GetFileInformationByHandleEx(handle, 1, out FileStandardInfo file,
                Marshal.SizeOf<FileStandardInfo>()) || file.NumberOfLinks != 1)))
            throw new InvalidDataException();
        return new(info.Volume, info.Id);
    }

    private static void MarkForDeletion(SafeFileHandle handle)
    {
        byte delete = 1;
        _ = SetFileInformationByHandle(handle, 4, ref delete, sizeof(byte));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo { public ulong Volume; public Guid Id; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint security, FileMode mode, uint flags, nint template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileIdInfo info, int size);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileStandardInfo info, int size);
    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass,
        ref byte value, int size);
}
