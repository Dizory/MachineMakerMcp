using System.Buffers.Binary;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Inputs are snapshots already validated by ReadPackage. Keep a single local coordinate
// system and copy complete command streams so lines retain their color and Snap order.
internal static class SwissOsdGroup
{
    private const int Header = 105, Box = 65, Matrix = 129;

    internal static byte[] Combine(byte[][] members, CancellationToken token) =>
        Combine(members, token, false, out _);

    internal static byte[] Combine(byte[][] members, CancellationToken token, bool rebaseTranslations,
        out double[][] translations)
    {
        byte[] first = members[0];
        bool boxed = first[Header] == 6;
        int matrix = boxed ? Header + Box : Header;
        int body = matrix + Matrix;
        long length = body;
        translations = new double[members.Length][];
        for (int index = 0; index < members.Length; index++)
        {
            var member = members[index];
            token.ThrowIfCancellationRequested();
            if ((member[Header] == 6) != boxed || !first.AsSpan(0, Header).SequenceEqual(member.AsSpan(0, Header)))
                throw Profile();
            translations[index] = Offset(first.AsSpan(matrix + 1, Matrix - 1),
                member.AsSpan(matrix + 1, Matrix - 1), rebaseTranslations);
            length += member.Length - body;
            if (length > MillingInventory.ImageLimit) throw new McpException("SWISS_OSD_GROUP_SIZE");
        }

        byte[] output = new byte[(int)length];
        first.AsSpan(0, body).CopyTo(output);
        int start = body, blocks = 0, surfaceVertices = 0;
        Span<double> bounds = stackalloc double[6];
        for (int index = 0; index < members.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var member = members[index];
            var delta = translations[index];
            if (boxed)
            {
                // Only the six local extrema are understood. Never combine opaque Box data.
                if (member.AsSpan(matrix - 16, 16).ContainsAnyExcept((byte)0)) throw Profile();
                for (int i = 0; i < 6; i++)
                {
                    int offset = Header + 1 + i * sizeof(double);
                    bounds[i] = BinaryPrimitives.ReadDoubleLittleEndian(member.AsSpan(offset));
                    double shifted = AddExact(bounds[i], delta[i % 3]);
                    double old = BinaryPrimitives.ReadDoubleLittleEndian(output.AsSpan(offset));
                    BinaryPrimitives.WriteDoubleLittleEndian(output.AsSpan(offset),
                        i < 3 ? Math.Min(old, shifted) : Math.Max(old, shifted));
                }
            }

            var target = output.AsSpan(start, member.Length - body);
            member.AsSpan(body).CopyTo(target);
            PlaceBody(target, boxed ? bounds : [], delta, ref blocks, ref surfaceVertices, token);
            start += target.Length;
        }
        return output;
    }

    // A very remote origin can round away the separation of two independently localized
    // members even when the vertex rebase is exact. Compare their relative displacements.
    internal static void CheckLocalOffsets(IEnumerable<double[]> matrices, double[][] translations)
    {
        double[] first = matrices.First();
        foreach (var (member, delta) in matrices.Zip(translations))
        {
            for (int row = 0; row < 12; row += 4)
            {
                double expected = first[row] * delta[0] + first[row + 1] * delta[1] + first[row + 2] * delta[2];
                double actual = member[row + 3] - first[row + 3];
                if (!(Math.Abs(actual - expected) <= 1e-8)) throw Precision();
            }
        }
    }

    private static double[] Offset(ReadOnlySpan<byte> first, ReadOnlySpan<byte> current, bool allow)
    {
        if (first.SequenceEqual(current)) return [0, 0, 0];
        if (!allow) throw new McpException("SWISS_OSD_GROUP_MATRIX");
        var basis = ReadPose(first);
        var member = ReadPose(current);
        if (!AssemblyTools.IsRigid(basis, 0) || !AssemblyTools.IsRigid(member, 0))
            throw new McpException("SWISS_OSD_GROUP_MATRIX");

        // The shared rotation stays in the first Matrix. A signed permutation lets us
        // apply R^T to the translation difference by selecting and signing one term.
        // Never round a nearly axis-aligned rotation to the nearest quarter turn.
        double[] delta = new double[3];
        for (int row = 0; row < 12; row += 4)
        for (int col = 0; col < 3; col++)
        {
            double sign = basis[row + col];
            if (sign != member[row + col] || sign is not (-1 or 0 or 1))
                throw new McpException("SWISS_OSD_GROUP_MATRIX");
        }
        for (int row = 0; row < 12; row += 4)
        {
            double difference = AddExact(member[row + 3], -basis[row + 3]);
            for (int col = 0; col < 3; col++)
                if (basis[row + col] != 0) delta[col] = basis[row + col] * difference;
        }
        return delta;

        static double[] ReadPose(ReadOnlySpan<byte> matrix)
        {
            double[] pose = new double[16];
            for (int col = 0; col < 4; col++)
            for (int row = 0; row < 4; row++)
                pose[4 * row + col] = BinaryPrimitives.ReadDoubleLittleEndian(matrix[((4 * col + row) * sizeof(double))..]);
            return pose;
        }
    }

    private static double AddExact(double a, double b)
    {
        if (b == 0) return a;
        double sum = a + b;
        // FastTwoSum: subtract the larger operand first to expose even a lost low bit.
        if (!double.IsFinite(sum) || (Math.Abs(a) >= Math.Abs(b) ? sum - a != b : sum - b != a))
            throw Precision();
        return sum;
    }

    private static void PlaceBody(Span<byte> data, ReadOnlySpan<double> bounds, ReadOnlySpan<double> delta,
        ref int blocks, ref int surfaceVertices, CancellationToken token)
    {
        int mode = 0, vertices = 0;
        bool surface = false, color = false, normal = false;
        bool shift = delta[0] != 0 || delta[1] != 0 || delta[2] != 0;
        for (int i = 0; i < data.Length; i = MachineTools.NextRecord(data, i))
        {
            token.ThrowIfCancellationRequested();
            var payload = data[(i + 1)..];
            switch (data[i])
            {
                case 0 when mode == 0:
                    mode = BinaryPrimitives.ReadInt32LittleEndian(payload);
                    if (mode is not (1 or 4) || mode == 1 && !surface) throw Profile();
                    if (++blocks > 250_000) throw new McpException("SWISS_OSD_GROUP_SIZE");
                    // Mesh-writer lines inherit color from this member's preceding triangles.
                    if (mode == 4) color = normal = false;
                    vertices = 0;
                    break;
                case 1 when mode != 0:
                    if (vertices == 0 || vertices % (mode == 4 ? 3 : 2) != 0) throw Profile();
                    if (mode == 4)
                    {
                        surface = true;
                        surfaceVertices += vertices;
                        if (surfaceVertices > 3 * OsdMesh.Limit) throw new McpException("SWISS_OSD_GROUP_SIZE");
                    }
                    mode = 0;
                    break;
                case 2 when mode == 4:
                    normal = true;
                    break;
                case 3 when color && (mode == 1 || mode == 4 && normal):
                    for (int j = 0; j < 3; j++)
                    {
                        var coordinate = payload[(j * sizeof(float))..];
                        float value = BinaryPrimitives.ReadSingleLittleEndian(coordinate);
                        if (!bounds.IsEmpty && (value < bounds[j] || value > bounds[j + 3])) throw Profile();
                        if (delta[j] == 0) continue;
                        double shifted = AddExact(value, delta[j]);
                        if ((float)shifted != shifted) throw Precision();
                        BinaryPrimitives.WriteSingleLittleEndian(coordinate, (float)shifted);
                    }
                    vertices++;
                    break;
                case 4 when mode != 0:
                    color = true;
                    break;
                case 8 or 9 or 10 when mode == 0:
                    if (!shift) break;
                    foreach (int field in OsdSnapRecord.PositionOffsets(data[i]))
                    for (int j = 0; j < 3; j++)
                    {
                        var coordinate = payload[((field + j) * sizeof(double))..];
                        double value = BinaryPrimitives.ReadDoubleLittleEndian(coordinate);
                        BinaryPrimitives.WriteDoubleLittleEndian(coordinate, AddExact(value, delta[j]));
                    }
                    break;
                default:
                    throw Profile();
            }
        }
        if (!surface || mode != 0) throw Profile();
    }

    private static McpException Profile() => new("SWISS_OSD_GROUP_PROFILE");
    private static McpException Precision() => new("SWISS_OSD_GROUP_PRECISION");
}
