using System.Buffers.Binary;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Inputs are snapshots already validated by ReadPackage. Keep a single local coordinate
// system while transforming members. Merge their draw passes after placement.
internal static class SwissOsdGroup
{
    private const int Header = 105, Box = 65, Matrix = 129;

    internal static byte[] Combine(byte[][] members, CancellationToken token) =>
        Combine(members, token, false, out _);

    internal static byte[] Combine(byte[][] members, CancellationToken token, bool rebaseTranslations,
        out double[][] translations) =>
        Combine(members, token, rebaseTranslations, false, out translations, out _);

    internal static byte[] Combine(byte[][] members, CancellationToken token, bool rebaseTranslations,
        bool rebaseOrientations, out double[][] translations, out double[][] rotations)
    {
        if (rebaseOrientations && !rebaseTranslations) throw new McpException("SWISS_OSD_TRANSLATIONS_REQUIRED");
        if (rebaseOrientations && members.Any(HasFreeOrientation))
        {
            OsdGrouping.Result grouped;
            try { grouped = OsdGrouping.Combine(members, null, token); }
            catch (McpException ex) when (ex.Message is "OSD_GROUP_MATRIX" or "OSD_GROUP_SIZE")
            { throw new McpException("SWISS_" + ex.Message); }
            translations = grouped.RelativeMatrices.Select(m => new[] { m[3], m[7], m[11] }).ToArray();
            rotations = grouped.RelativeMatrices
                .Select(m => new[] { m[0], m[1], m[2], m[4], m[5], m[6], m[8], m[9], m[10] }).ToArray();
            return grouped.Bytes;
        }
        byte[] first = members[0];
        bool boxed = first[Header] == 6;
        int matrix = boxed ? Header + Box : Header;
        int body = matrix + Matrix;
        long length = body;
        translations = new double[members.Length][];
        rotations = new double[members.Length][];
        for (int index = 0; index < members.Length; index++)
        {
            var member = members[index];
            token.ThrowIfCancellationRequested();
            if ((member[Header] == 6) != boxed || !first.AsSpan(0, Header).SequenceEqual(member.AsSpan(0, Header)))
                throw Profile();
            (translations[index], rotations[index]) = RelativePose(first.AsSpan(matrix + 1, Matrix - 1),
                member.AsSpan(matrix + 1, Matrix - 1), rebaseTranslations, rebaseOrientations);
            length += member.Length - body;
            if (length > MillingInventory.ImageLimit) throw new McpException("SWISS_OSD_GROUP_SIZE");
        }

        byte[] output = new byte[(int)length];
        first.AsSpan(0, body).CopyTo(output);
        int start = body, blocks = 0, surfaceVertices = 0;
        Span<double> bounds = stackalloc double[6];
        Span<Component> axes = stackalloc Component[3];
        for (int index = 0; index < members.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var member = members[index];
            var delta = translations[index];
            var rotation = rotations[index];
            for (int row = 0; row < 3; row++)
            for (int col = 0; col < 3; col++)
            {
                double sign = rotation[3 * row + col];
                if (sign != 0) axes[row] = new(col, sign);
            }
            if (boxed)
            {
                // Only the six local extrema are understood. Never combine opaque Box data.
                if (member.AsSpan(matrix - 16, 16).ContainsAnyExcept((byte)0)) throw Profile();
                for (int i = 0; i < 6; i++)
                    bounds[i] = BinaryPrimitives.ReadDoubleLittleEndian(member.AsSpan(Header + 1 + i * sizeof(double)));
                for (int i = 0; i < 6; i++)
                {
                    int offset = Header + 1 + i * sizeof(double);
                    var (source, sign) = axes[i % 3];
                    // Negative axes exchange the lower and upper source extrema.
                    bool useUpper = (i >= 3) != (sign < 0);
                    double shifted = AddExact(sign * bounds[source + (useUpper ? 3 : 0)], delta[i % 3]);
                    double old = BinaryPrimitives.ReadDoubleLittleEndian(output.AsSpan(offset));
                    BinaryPrimitives.WriteDoubleLittleEndian(output.AsSpan(offset),
                        i < 3 ? Math.Min(old, shifted) : Math.Max(old, shifted));
                }
            }

            var target = output.AsSpan(start, member.Length - body);
            member.AsSpan(body).CopyTo(target);
            PlaceBody(target, boxed ? bounds : [], axes, delta, ref blocks, ref surfaceVertices, token);
            start += target.Length;
        }
        return OsdGrouping.MergePasses(output, body, token, "SWISS_OSD_GROUP_SIZE");
    }

    private static bool HasFreeOrientation(byte[] member)
    {
        int start = (member[Header] == 6 ? Header + Box : Header) + 1;
        for (int col = 0; col < 3; col++)
        for (int row = 0; row < 3; row++)
        {
            double value = BinaryPrimitives.ReadDoubleLittleEndian(member.AsSpan(start + (col * 4 + row) * sizeof(double)));
            if (value is not (-1 or 0 or 1)) return true;
        }
        return false;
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

    internal static void CheckLocalRotations(IEnumerable<double[]> matrices, double[][] rotations)
    {
        double[] first = matrices.First();
        foreach (var (member, rotation) in matrices.Zip(rotations))
        for (int row = 0; row < 12; row += 4)
        for (int col = 0; col < 3; col++)
        {
            double expected = first[row] * rotation[col] + first[row + 1] * rotation[3 + col]
                + first[row + 2] * rotation[6 + col];
            if (!(Math.Abs(member[row + col] - expected) <= 1e-8)) throw Precision();
        }
    }

    private static (double[] Translation, double[] Rotation) RelativePose(ReadOnlySpan<byte> first,
        ReadOnlySpan<byte> current, bool rebaseTranslations, bool rebaseOrientations)
    {
        if (first.SequenceEqual(current)) return ([0, 0, 0], [1,0,0, 0,1,0, 0,0,1]);
        if (!rebaseTranslations) throw new McpException("SWISS_OSD_GROUP_MATRIX");
        var basis = ReadPose(first);
        var member = ReadPose(current);
        if (!AssemblyTools.IsRigid(basis, 0) || !AssemblyTools.IsRigid(member, 0))
            throw new McpException("SWISS_OSD_GROUP_MATRIX");

        // The first Matrix stays in the group. In its coordinates the member pose
        // is Q = R0^T Ri, d = R0^T (ti - t0). Select and sign components exactly.
        double[] delta = new double[3];
        double[] rotation = new double[9];
        for (int row = 0; row < 12; row += 4)
        for (int col = 0; col < 3; col++)
        {
            double sign = basis[row + col];
            double other = member[row + col];
            if (sign is not (-1 or 0 or 1) || other is not (-1 or 0 or 1) ||
                (!rebaseOrientations && sign != other))
                throw new McpException("SWISS_OSD_GROUP_MATRIX");
        }
        for (int row = 0; row < 12; row += 4)
        {
            double difference = AddExact(member[row + 3], -basis[row + 3]);
            for (int col = 0; col < 3; col++)
            {
                double sign = basis[row + col];
                if (sign == 0) continue;
                delta[col] = sign * difference;
                for (int j = 0; j < 3; j++)
                    if (member[row + j] != 0) rotation[3 * col + j] = sign * member[row + j];
            }
        }
        return (delta, rotation);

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

    private readonly record struct Component(int Source, double Sign);

    private static void TransformVector(Span<byte> data, ReadOnlySpan<Component> axes, bool single,
        ReadOnlySpan<double> delta = default, ReadOnlySpan<double> bounds = default)
    {
        // Read all components before overwriting any of them. Box checks use the source frame.
        Span<double> xyz = stackalloc double[3];
        for (int j = 0; j < 3; j++)
        {
            double value = single ? BinaryPrimitives.ReadSingleLittleEndian(data[(j * sizeof(float))..])
                : BinaryPrimitives.ReadDoubleLittleEndian(data[(j * sizeof(double))..]);
            if (!bounds.IsEmpty && (value < bounds[j] || value > bounds[j + 3])) throw Profile();
            xyz[j] = value;
        }
        for (int j = 0; j < 3; j++)
        {
            var (source, sign) = axes[j];
            double value = sign * xyz[source];
            if (!delta.IsEmpty) value = AddExact(value, delta[j]);
            if (single)
            {
                if ((float)value != value) throw Precision();
                BinaryPrimitives.WriteSingleLittleEndian(data[(j * sizeof(float))..], (float)value);
            }
            else BinaryPrimitives.WriteDoubleLittleEndian(data[(j * sizeof(double))..], value);
        }
    }

    private static void PlaceBody(Span<byte> data, ReadOnlySpan<double> bounds,
        ReadOnlySpan<Component> axes, ReadOnlySpan<double> delta,
        ref int blocks, ref int surfaceVertices, CancellationToken token)
    {
        int mode = 0, vertices = 0;
        bool surface = false, color = false, normal = false;
        bool explicitShadeWire = data.Length >= 2 && data[0] == 5 && data[1] == 1;
        bool wire = false;
        bool shift = delta[0] != 0 || delta[1] != 0 || delta[2] != 0;
        bool rotate = axes[0] != new Component(0, 1) || axes[1] != new Component(1, 1) ||
            axes[2] != new Component(2, 1);
        for (int i = 0; i < data.Length; i = MachineTools.NextRecord(data, i))
        {
            token.ThrowIfCancellationRequested();
            var payload = data[(i + 1)..];
            switch (data[i])
            {
                case 0 when mode == 0:
                    mode = BinaryPrimitives.ReadInt32LittleEndian(payload);
                    if (mode is not (1 or 4) || mode == 1 && !surface) throw Profile();
                    if (explicitShadeWire && (mode == 1) != wire) throw Profile();
                    if (++blocks > 250_000) throw new McpException("SWISS_OSD_GROUP_SIZE");
                    // Mesh-writer lines inherit color from this member's preceding triangles.
                    if (mode == 4)
                    {
                        normal = false;
                        if (!explicitShadeWire) color = false;
                    }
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
                    if (rotate) TransformVector(payload, axes, single: true);
                    normal = true;
                    break;
                case 3 when color && (mode == 1 || mode == 4 && normal):
                    if (rotate || shift || !bounds.IsEmpty)
                        TransformVector(payload, axes, single: true, delta, bounds);
                    vertices++;
                    break;
                case 5 when explicitShadeWire && mode == 0 && payload[0] == 1 && (i == 0 || wire):
                    wire = false;
                    color = false;
                    break;
                case 5 when explicitShadeWire && mode == 0 && surface && !wire && payload[0] == 0:
                    wire = true;
                    break;
                case 4 when mode != 0 || explicitShadeWire:
                    color = true;
                    break;
                case 8 or 9 or 10 when mode == 0:
                    if (!shift && !rotate) break;
                    foreach (int field in OsdSnapRecord.PositionOffsets(data[i]))
                        TransformVector(payload[(field * sizeof(double))..], axes, single: false, delta);
                    if (rotate)
                        TransformVector(payload[(OsdSnapRecord.NormalOffset(data[i]) * sizeof(double))..], axes, single: false);
                    break;
                default:
                    throw Profile();
            }
        }
        if (!surface || mode != 0 || explicitShadeWire && !wire) throw Profile();
    }

    private static McpException Profile() => new("SWISS_OSD_GROUP_PROFILE");
    private static McpException Precision() => new("SWISS_OSD_GROUP_PRECISION");
}
