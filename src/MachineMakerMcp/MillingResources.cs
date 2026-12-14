using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MachineMakerMcp;

// Only the two TextAssets required by ChangeKinematicsByTemplateType.
// The installed Unity 2022 files use format 22 without an embedded type tree.
internal sealed record MillingResources(string Geometry, string Extensions)
{
    internal const string Template = "MillMachine_3d_Z_Tool_YX_Workpiece";
    private const int MaxBytes = 32 * 1024 * 1024;
    private const string GeometryHash = "946c9a2ee57312ee226b64e0552321fdcd25d3590bcee10485456d71c7d92f7e";
    private const string ExtensionsHash = "19cb711238dc8ebc66b3a07ba461ed0577beb959246e48889c15c32540ab2690";

    public static MillingResources Load(string installation)
    {
        using var file = File.OpenRead(Path.Combine(installation, "MachineMaker_Data", "resources.assets"));
        if (file.Length is < 64 or > MaxBytes) throw Invalid();
        var buffer = new byte[(int)file.Length];
        file.ReadExactly(buffer);
        return Parse(buffer);
    }

    private static InvalidDataException Invalid() => new("MILLING_RESOURCES_INVALID");

    internal static MillingResources Parse(ReadOnlySpan<byte> file)
    {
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

        string? geometry = null, extensions = null;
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
            var item = file.Slice((int)(start + offset), length);
            int cursor = 0;
            int nameLength = Int(item, ref cursor);
            var name = Take(item, ref cursor, nameLength);
            bool isGeometry = name.SequenceEqual("MillMachine_3d_Z_Tool_YX_Workpiece"u8);
            if (!isGeometry && !name.SequenceEqual("MillingMachineExtensions"u8)) continue;
            cursor = (cursor + 3) & ~3;
            int textLength = Int(item, ref cursor);
            var text = Take(item, ref cursor, textLength);
            if ((isGeometry ? geometry : extensions) != null ||
                Convert.ToHexStringLower(SHA256.HashData(text)) != (isGeometry ? GeometryHash : ExtensionsHash))
                throw Invalid();
            if (isGeometry) geometry = Encoding.UTF8.GetString(text);
            else extensions = Encoding.UTF8.GetString(text);
        }
        return new(geometry ?? throw Invalid(), extensions ?? throw Invalid());
    }

    private static int Int(ReadOnlySpan<byte> bytes, ref int pos) =>
        BinaryPrimitives.ReadInt32LittleEndian(Take(bytes, ref pos, 4));

    private static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> bytes, ref int pos, int count)
    {
        if (count < 0 || pos < 0 || pos > bytes.Length - count) throw Invalid();
        var result = bytes.Slice(pos, count);
        pos += count;
        return result;
    }
}
