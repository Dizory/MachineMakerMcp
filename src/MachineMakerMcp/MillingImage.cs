using System.Buffers.Binary;
using System.Security.Cryptography;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Drafts assign one local pose to one complete v2 stream. General OSD inspection is independent.
internal static class MillingImage
{
    private const int Header = 105, MatrixSize = 1 + 16 * sizeof(double);

    private static (int Matrix, bool HasBox) Locate(ReadOnlySpan<byte> data)
    {
        int matrix = -1;
        bool box = false;
        for (int i = Header; i < data.Length; i = MachineTools.NextRecord(data, i))
        {
            if (data[i] == 6) box = true;
            if (data[i] != 7) continue;
            if (matrix >= 0) throw new McpException("OSD_MULTIPLE_MATRICES");
            matrix = i;
        }
        return (matrix, box);
    }

    internal static int CheckInput(ReadOnlySpan<byte> data)
    {
        int size = data.Length + (Locate(data).Matrix < 0 ? MatrixSize : 0);
        if (size > StepWorker.ImageLimit) throw new McpException("OSD_DRAFT_TOO_LARGE");
        return size;
    }

    internal const int MaxImages = 64;
    internal const long MaxTotalBytes = 4L * MillingInventory.ImageLimit;

    internal static byte[] WithPlacement(byte[] source, double[] matrix)
    {
        if (matrix.Length != 16 || !AssemblyTools.IsRigid(matrix)) throw new InvalidDataException("POSE_MISMATCH");
        int offset = Locate(source).Matrix;
        byte[] result;
        if (offset >= 0) result = (byte[])source.Clone();
        else
        {
            offset = Header;
            result = new byte[CheckInput(source)];
            source.AsSpan(0, Header).CopyTo(result);
            result[offset] = 7;
            source.AsSpan(Header).CopyTo(result.AsSpan(Header + MatrixSize));
        }
        for (int i = 0; i < 16; i++)
            BinaryPrimitives.WriteDoubleLittleEndian(result.AsSpan(offset + 1 + sizeof(double) * ((i % 4) * 4 + i / 4)), matrix[i]);
        return result;
    }

    internal static void WriteCopy(Stream destination, ReadOnlySpan<byte> data)
    {
        // Without Box or Matrix, MachineCore 19/20 skips the requested pose during save.
        if (Locate(data) == (-1, false))
        {
            destination.Write(data[..Header]);
            Span<byte> identity = stackalloc byte[MatrixSize];
            identity.Clear();
            identity[0] = 7;
            for (int i = 0; i < 16; i += 5)
                BinaryPrimitives.WriteDoubleLittleEndian(identity[(1 + i * sizeof(double))..], 1);
            destination.Write(identity);
            data = data[Header..];
        }
        destination.Write(data);
    }

    private static byte[] BodyDigest(ReadOnlySpan<byte> data, int matrix)
    {
        if (matrix < 0) return SHA256.HashData(data);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(data[..matrix]);
        hash.AppendData(data[(matrix + MatrixSize)..]);
        return hash.GetHashAndReset();
    }

    internal static void Verify(ReadOnlySpan<byte> original, ReadOnlySpan<byte> saved, ReadOnlySpan<double> expected)
    {
        int offset;
        try { offset = Locate(saved).Matrix; }
        catch (McpException) { throw new InvalidDataException("OSD_CONTENT_MISMATCH"); }
        if (!BodyDigest(original, Locate(original).Matrix).AsSpan().SequenceEqual(BodyDigest(saved, offset)))
            throw new InvalidDataException("OSD_CONTENT_MISMATCH");
        for (int i = 0; i < 16; i++)
        {
            int columnIndex = (i % 4) * 4 + i / 4;
            double actual = offset < 0 ? (i % 5 == 0 ? 1 : 0)
                : BinaryPrimitives.ReadDoubleLittleEndian(saved[(offset + 1 + columnIndex * sizeof(double))..]);
            if (!(Math.Abs(actual - expected[i]) <= 1e-8)) throw new InvalidDataException("POSE_MISMATCH");
        }
    }
}
