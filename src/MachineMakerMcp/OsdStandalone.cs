using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace MachineMakerMcp;

internal static class OsdStandalone
{
    private const int HeaderSize = 105;

    // The inspection API counts stream entries before welding or triangulation.
    // Unlike the placement profile in OsdExchange it also accepts an absent or late Matrix.
    internal static string Report(ReadOnlySpan<byte> data, CancellationToken token)
    {
        double[] matrix = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        var color = new Vector3(0.6f);
        var groups = new HashSet<Vector3>();
        var snaps = new HashSet<SnapKey>();
        int vertices = 0, normals = 0, lines = 0;
        int mode = 0, primitiveVertices = 0, primitiveNormals = 0;
        Span<double> snap = stackalloc double[13];
        for (int offset = HeaderSize; offset < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int end = MachineTools.NextRecord(data, offset);
            byte opcode = data[offset];
            ReadOnlySpan<byte> payload = data[(offset + 1)..end];
            switch (opcode)
            {
                case 0:
                    mode = BinaryPrimitives.ReadInt32LittleEndian(payload);
                    if (mode <= 3) lines++;
                    primitiveVertices = primitiveNormals = 0;
                    break;
                case 1:
                    if (mode >= 4)
                    {
                        vertices += primitiveVertices;
                        normals += primitiveNormals;
                    }
                    mode = 0;
                    break;
                case 2:
                    ReadVector(payload);
                    if (mode >= 4) primitiveNormals++;
                    break;
                case 3:
                    if (mode == 0) throw new InvalidDataException("OSD vertex outside a primitive.");
                    ReadVector(payload);
                    if (mode >= 4)
                    {
                        if (primitiveVertices == 0) groups.Add(color);
                        primitiveVertices++;
                        primitiveNormals = Math.Max(primitiveNormals, primitiveVertices);
                    }
                    break;
                case 4:
                    color = ReadVector(payload);
                    break;
                case 7:
                    ReadMatrix(payload, matrix);
                    break;
                case 8:
                case 9:
                case 10:
                    OsdSnapRecord.Project(opcode, payload, null, snap);
                    snaps.Add(SnapKey.From(opcode, snap));
                    break;
            }
            offset = end;
        }

        return JsonSerializer.Serialize(new
        {
            version = 2, vertices, normals, groups = groups.Count, lines, snaps = snaps.Count, matrixRowMajor = matrix
        });
    }

    private static Vector3 ReadVector(ReadOnlySpan<byte> payload)
    {
        var value = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(payload),
            BinaryPrimitives.ReadSingleLittleEndian(payload[4..]), BinaryPrimitives.ReadSingleLittleEndian(payload[8..]));
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z))
            throw new InvalidDataException("Nonfinite OSD vertex, normal, or color.");
        return value;
    }

    private static void ReadMatrix(ReadOnlySpan<byte> payload, Span<double> matrix)
    {
        for (int row = 0; row < 4; row++)
        {
            for (int column = 0; column < 4; column++)
            {
                double value = BinaryPrimitives.ReadDoubleLittleEndian(payload[((4 * column + row) * sizeof(double))..]);
                if (!double.IsFinite(value)) throw new InvalidDataException("Nonfinite OSD Matrix.");
                matrix[4 * row + column] = value;
            }
        }
    }

    // Snap fields were compared at float32 precision by the inspection reader.
    private readonly record struct SnapKey(byte Opcode, Vector3 First, Vector3 Second, Vector3 Third, Vector3 Fourth,
        float Radius)
    {
        internal static SnapKey From(byte opcode, ReadOnlySpan<double> fields) => opcode switch
        {
            8 => new(opcode, Triple(fields), Triple(fields[3..]), default, default, 0),
            9 => new(opcode, Triple(fields), Triple(fields[3..]), Triple(fields[6..]), default, 0),
            10 => new(opcode, Triple(fields), Triple(fields[3..]), Triple(fields[7..]), Triple(fields[10..]), (float)fields[6]),
            _ => throw new InvalidDataException("Unexpected OSD Snap opcode.")
        };

        private static Vector3 Triple(ReadOnlySpan<double> fields) => new((float)fields[0], (float)fields[1], (float)fields[2]);
    }
}
