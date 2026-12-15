using System.Buffers.Binary;

namespace MachineMakerMcp;

internal static class OsdSnapRecord
{
    const byte Point = 8;
    const byte Line = 9;
    const byte Arc = 10;

    internal sealed record PointGeometry(double[] position, double[] normal);

    internal static void Project(byte opcode, ReadOnlySpan<byte> payload, double[]? matrix, Span<double> values)
    {
        int count = ValueCount(opcode);
        if (payload.Length != count * sizeof(double) || values.Length < count)
            throw new InvalidDataException($"Invalid OSD snap record size for opcode {opcode}.");

        for (int i = 0; i < count; i++)
        {
            double value = BinaryPrimitives.ReadDoubleLittleEndian(payload[(i * sizeof(double))..]);
            if (!double.IsFinite(value))
                throw new InvalidDataException($"Non-finite OSD snap value for opcode {opcode}.");
            values[i] = value;
        }

        if (matrix is null)
            return;

        foreach (int offset in PositionOffsets(opcode))
            Transform(values[offset..], matrix, translate: true);
        Transform(values[NormalOffset(opcode)..], matrix, translate: false);
    }

    internal static int NormalOffset(byte opcode) => opcode == Line ? 6 : 3;

    // Offsets in doubles. The normal and the radius of an arc are never positions.
    internal static ReadOnlySpan<int> PositionOffsets(byte opcode) => opcode switch
    {
        Point => [0],
        Line => [0, 3],
        Arc => [0, 7, 10],
        _ => throw new InvalidDataException($"Invalid OSD snap opcode {opcode}.")
    };

    internal static object Describe(byte opcode, ReadOnlySpan<double> values)
    {
        if (values.Length < ValueCount(opcode))
            throw new InvalidDataException($"Invalid OSD snap record size for opcode {opcode}.");

        return opcode switch
        {
            Point => new PointGeometry(values[..3].ToArray(), values[3..6].ToArray()),
            Line => new { start = values[..3].ToArray(), end = values[3..6].ToArray(), normal = values[6..9].ToArray() },
            Arc => new
            {
                center = values[..3].ToArray(),
                normal = values[3..6].ToArray(),
                radius = values[6],
                start = values[7..10].ToArray(),
                end = values[10..13].ToArray()
            },
            _ => throw new InvalidDataException($"Invalid OSD snap opcode {opcode}.")
        };
    }

    static int ValueCount(byte opcode) => opcode switch
    {
        Point => 6,
        Line => 9,
        Arc => 13,
        _ => throw new InvalidDataException($"Invalid OSD snap opcode {opcode}.")
    };

    static void Transform(Span<double> vector, ReadOnlySpan<double> matrix, bool translate)
    {
        double x = vector[0], y = vector[1], z = vector[2];
        for (int row = 0; row < 3; row++)
        {
            int offset = row * 4;
            double value = matrix[offset] * x + matrix[offset + 1] * y + matrix[offset + 2] * z;
            if (translate)
                value += matrix[offset + 3];
            if (!double.IsFinite(value))
                throw new InvalidDataException("OSD snap projection overflowed.");
            vector[row] = value;
        }
    }
}
