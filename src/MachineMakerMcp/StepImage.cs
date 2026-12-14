using System.Buffers.Binary;

namespace MachineMakerMcp;

internal static class StepImage
{
    private const int HeaderSize = 105;
    private const int MatrixSize = 16 * sizeof(double);

    internal static byte[] Place(ReadOnlySpan<byte> original, double[] localMatrixRowMajor)
    {
        CheckPose(localMatrixRowMajor);
        int matrix = LocateIdentity(original);
        byte[] copy = original.ToArray();
        for (int i = 0; i < 16; i++)
            BinaryPrimitives.WriteDoubleLittleEndian(copy.AsSpan(matrix + ColumnMajorOffset(i)), localMatrixRowMajor[i]);
        return copy;
    }

    internal static void Verify(ReadOnlySpan<byte> original, ReadOnlySpan<byte> copy, double[] localMatrixRowMajor)
    {
        CheckPose(localMatrixRowMajor);
        int matrix = LocateIdentity(original);
        int end = matrix + MatrixSize;
        if (copy.Length != original.Length || !copy[..matrix].SequenceEqual(original[..matrix]) ||
            !copy[end..].SequenceEqual(original[end..]))
            throw new InvalidDataException("OSD copy differs outside the matrix payload.");

        for (int i = 0; i < 16; i++)
        {
            long actual = BinaryPrimitives.ReadInt64LittleEndian(copy[(matrix + ColumnMajorOffset(i))..]);
            if (actual != BitConverter.DoubleToInt64Bits(localMatrixRowMajor[i]))
                throw new InvalidDataException("OSD copy matrix differs from the requested pose.");
        }
    }

    private static void CheckPose(double[] pose)
    {
        if (pose is null || !AssemblyTools.IsRigid(pose))
            throw new InvalidDataException("Expected a rigid OSD pose.");
    }

    private static int LocateIdentity(ReadOnlySpan<byte> data)
    {
        // The caller has already checked the STEP geometry and header.
        int matrix = -1;
        for (int offset = HeaderSize; offset < data.Length;)
        {
            int end = MachineTools.NextRecord(data, offset);
            if (data[offset] == 7)
            {
                if (matrix >= 0)
                    throw new InvalidDataException("Multiple OSD matrices.");
                matrix = offset + 1;
                for (int i = 0; i < 16; i++)
                {
                    double expected = i % 5 == 0 ? 1 : 0;
                    if (BinaryPrimitives.ReadDoubleLittleEndian(data[(matrix + i * sizeof(double))..end]) != expected)
                        throw new InvalidDataException("Expected an identity OSD matrix.");
                }
            }
            offset = end;
        }

        if (matrix < 0)
            throw new InvalidDataException("Missing explicit OSD matrix.");
        return matrix;
    }

    private static int ColumnMajorOffset(int rowMajorIndex) =>
        (rowMajorIndex % 4 * 4 + rowMajorIndex / 4) * sizeof(double);
}
