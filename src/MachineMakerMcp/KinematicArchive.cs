using System.IO.Compression;
using System.Security.Cryptography;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicArchive
{
    private const string Code = "KINEMATIC_ARCHIVE";

    internal sealed record Result(string Path, string Sha256, int FileCount);

    internal static async Task<Result> Create(string folder, string id, string xmlSha256,
        IReadOnlyDictionary<string, string> images, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        folder = LocalSnapshot.LocalPath(Path.TrimEndingDirectorySeparator(folder), Code + "_PATH");
        string path = Path.Combine(folder, id + ".zip");
        bool created = false;
        try
        {
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                4096, FileOptions.Asynchronous);
            created = true;
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                await WriteEntry(zip, folder, id + ".xml", xmlSha256, MillingInventory.SmallLimit, token);
                foreach (var (relative, expectedHash) in images)
                {
                    int limit = relative.EndsWith(".ch", StringComparison.Ordinal)
                        ? ChWorker.ChLimit : MillingInventory.ImageLimit;
                    await WriteEntry(zip, folder, relative, expectedHash, limit, token);
                }
            }

            file.Position = 0;
            byte[] hash = await SHA256.HashDataAsync(file, token);
            return new(path, Convert.ToHexStringLower(hash), images.Count + 1);
        }
        catch
        {
            if (created) File.Delete(path);
            throw;
        }
    }

    private static async Task WriteEntry(ZipArchive zip, string folder, string relative, string expectedHash,
        int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string path = LocalSnapshot.LocalPath(Path.Combine(folder, relative), Code + "_PATH");
        byte[] bytes = await LocalSnapshot.Read(path, Code, token, limit);
        if (OsdTools.Hash(bytes) != expectedHash)
            throw new McpException(Code + "_HASH_MISMATCH");

        await using var entry = zip.CreateEntry(relative).Open();
        await entry.WriteAsync(bytes, token);
    }
}
