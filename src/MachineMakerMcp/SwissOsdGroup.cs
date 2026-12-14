using System.Buffers.Binary;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Inputs are snapshots already validated by ReadPackage. Keep a single local coordinate
// system and copy complete command streams so lines retain their color and Snap order.
internal static class SwissOsdGroup
{
    private const int Header = 105, Box = 65, Matrix = 129;

    internal static byte[] Combine(byte[][] members, CancellationToken token)
    {
        byte[] first = members[0];
        bool boxed = first[Header] == 6;
        int matrix = boxed ? Header + Box : Header;
        int body = matrix + Matrix;
        long length = body;
        foreach (var member in members)
        {
            token.ThrowIfCancellationRequested();
            if ((member[Header] == 6) != boxed || !first.AsSpan(0, Header).SequenceEqual(member.AsSpan(0, Header)))
                throw Profile();
            if (!first.AsSpan(matrix, Matrix).SequenceEqual(member.AsSpan(matrix, Matrix)))
                throw new McpException("SWISS_OSD_GROUP_MATRIX");
            length += member.Length - body;
            if (length > MillingInventory.ImageLimit) throw new McpException("SWISS_OSD_GROUP_SIZE");
        }

        byte[] output = new byte[(int)length];
        first.AsSpan(0, body).CopyTo(output);
        int start = body, blocks = 0, surfaceVertices = 0;
        Span<double> bounds = stackalloc double[6];
        foreach (var member in members)
        {
            token.ThrowIfCancellationRequested();
            if (boxed)
            {
                // Only the six local extrema are understood. Never combine opaque Box data.
                if (member.AsSpan(matrix - 16, 16).ContainsAnyExcept((byte)0)) throw Profile();
                for (int i = 0; i < 6; i++)
                {
                    int offset = Header + 1 + i * sizeof(double);
                    bounds[i] = BinaryPrimitives.ReadDoubleLittleEndian(member.AsSpan(offset));
                    double old = BinaryPrimitives.ReadDoubleLittleEndian(output.AsSpan(offset));
                    BinaryPrimitives.WriteDoubleLittleEndian(output.AsSpan(offset),
                        i < 3 ? Math.Min(old, bounds[i]) : Math.Max(old, bounds[i]));
                }
            }

            ValidateBody(member, body, boxed ? bounds : [], ref blocks, ref surfaceVertices, token);
            member.AsSpan(body).CopyTo(output.AsSpan(start));
            start += member.Length - body;
        }
        return output;
    }

    private static void ValidateBody(ReadOnlySpan<byte> data, int start, ReadOnlySpan<double> bounds,
        ref int blocks, ref int surfaceVertices, CancellationToken token)
    {
        int mode = 0, vertices = 0;
        bool surface = false, color = false, normal = false;
        for (int i = start; i < data.Length; i = MachineTools.NextRecord(data, i))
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
                    if (!bounds.IsEmpty)
                        for (int j = 0; j < 3; j++)
                        {
                            float value = BinaryPrimitives.ReadSingleLittleEndian(payload[(j * 4)..]);
                            if (value < bounds[j] || value > bounds[j + 3]) throw Profile();
                        }
                    vertices++;
                    break;
                case 4 when mode != 0:
                    color = true;
                    break;
                case 8 or 9 or 10 when mode == 0:
                    break;
                default:
                    throw Profile();
            }
        }
        if (!surface || mode != 0) throw Profile();
    }

    private static McpException Profile() => new("SWISS_OSD_GROUP_PROFILE");
}
