using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace MachineMakerMcp;

// The list is returned separately. All paths refer to the newly written machine folder.
internal sealed record MillingInventory(string Schema, MillingInventory.Entry[] Files)
{
    internal const string Version = "mm.milling-files/1";
    internal const string Error = "MILLING_INVENTORY_FAILED";
    internal const int SmallLimit = 4 * 1024 * 1024;
    internal const int ImageLimit = StepWorker.ImageLimit;
    internal sealed record Entry(string Path, int Size, string Sha256);

    internal static bool IsImage(string name) =>
        Regex.IsMatch(name, @"\AImages/(?:Base|[XYZ](?:Part[A-F0-9]{16})?)\.osd\z");

    internal bool ValidFor(string id, int count, bool card)
    {
        if (Schema != Version || count is < 1 or > MillingImage.MaxImages ||
            Files == null || Files.Length != count + 1 + (card ? 1 : 0) ||
            !Regex.IsMatch(id, @"\AMM_[a-f0-9]{32}\z")) return false;
        long total = 0;
        string last = "";
        foreach (var row in Files)
        {
            if (row is not { Path: not null, Size: > 0, Sha256.Length: 64 } ||
                !row.Sha256.All(char.IsAsciiHexDigitLower) || string.CompareOrdinal(last, row.Path) >= 0)
                return false;
            last = row.Path;
            if (IsImage(row.Path))
            {
                if (row.Size > ImageLimit) return false;
                total += row.Size;
            }
            else if (row.Size > SmallLimit) return false;
        }
        // Ordinal order places every Images/ entry before MM_ and Preview.bmp.
        return Files.Take(count).All(row => IsImage(row.Path)) && total <= MillingImage.MaxTotalBytes &&
            Files[count].Path == id + ".xml" && (!card || Files[^1].Path == MillingCard.Output);
    }

    internal sealed class Capture
    {
        private readonly string folder;
        private readonly string id;
        private readonly int count;
        private readonly bool card;
        private readonly HashSet<string> pending = new(StringComparer.Ordinal);
        private readonly List<Entry> rows = [];
        private long remaining = MillingImage.MaxTotalBytes;

        internal Capture(string folder, string id, IEnumerable<string> imageKeys, bool card)
        {
            this.folder = folder;
            this.id = id;
            this.card = card;
            if (!Regex.IsMatch(id, @"\AMM_[a-f0-9]{32}\z")) throw new InvalidDataException(Error);
            foreach (string key in imageKeys)
            {
                string name = $"Images/{key}.osd";
                if (!IsImage(name) || !pending.Add(name) || pending.Count > MillingImage.MaxImages)
                    throw new InvalidDataException(Error);
            }
            count = pending.Count;
            if (count == 0) throw new InvalidDataException(Error);
            pending.Add(id + ".xml");
            if (card) pending.Add(MillingCard.Output);
        }

        // Hash exactly the snapshot supplied to the read-back checks, never a path from the XML.
        internal async Task<byte[]> Read(string name)
        {
            if (!pending.Remove(name) || File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException(Error);
            bool image = IsImage(name);
            int limit = image ? (int)Math.Min(remaining, ImageLimit) : SmallLimit;
            byte[] data;
            try
            {
                string path = AssemblyTools.LocalFile(folder, name);
                data = await LocalSnapshot.Read(path, "DRAFT", CancellationToken.None, limit);
            }
            catch (Exception ex) when (ex is ModelContextProtocol.McpException or IOException or UnauthorizedAccessException)
            {
                throw new InvalidDataException(Error, ex);
            }
            if (data.Length == 0) throw new InvalidDataException(Error);
            if (image) remaining -= data.Length;
            rows.Add(new(name, data.Length, Convert.ToHexStringLower(SHA256.HashData(data))));
            return data;
        }

        internal MillingInventory Finish()
        {
            if (pending.Count != 0) throw new InvalidDataException(Error);
            var result = new MillingInventory(Version, rows.OrderBy(r => r.Path, StringComparer.Ordinal).ToArray());
            if (!result.ValidFor(id, count, card)) throw new InvalidDataException(Error);
            // Reject unexpected entries without opening them or descending into other directories.
            var expected = rows.ToDictionary(r => r.Path, StringComparer.Ordinal);
            foreach (var prefix in new[] { "", "Images/" })
            {
                var directory = new DirectoryInfo(Path.Combine(folder, prefix));
                if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException(Error);
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException(Error);
                    if (prefix == "" && entry is DirectoryInfo && entry.Name == "Images") continue;
                    if (entry is not FileInfo f || !expected.Remove(prefix + f.Name, out var item) || f.Length != item.Size)
                        throw new InvalidDataException(Error);
                }
            }
            if (expected.Count != 0) throw new InvalidDataException(Error);
            return result;
        }
    }
}
