using System.Buffers.Binary;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Optional capture for the contact check. Ordinary file audits still stream without storing geometry.
internal sealed class ChGeometry(double[] osdMatrix, bool editorRoundoff = false)
{
    internal List<HullContact.Hull> Hulls { get; } = [];
    private readonly List<double[]> vertices = [];
    private readonly List<int[]> triangles = [];
    private bool matrixPending;
    internal bool MatrixPending => matrixPending;

    internal void Matrix(ReadOnlySpan<byte> data, bool inHull)
    {
        if (inHull || matrixPending) throw new McpException("CH_MATRIX_ORDER");
        // CHMaker copies the column-major OSD Matrix into each hull header. Its vertices
        // are already expressed in the parent's frame. Applying this matrix again would move them twice.
        for (int i = 0; i < 16; i++)
        {
            double actual = BinaryPrimitives.ReadDoubleLittleEndian(data[(8 * i)..]);
            double expected = osdMatrix[4 * (i % 4) + i / 4];
            // MM19 normalizes rotations on save, leaving the CH header unchanged.
            // cos(90°) can go from 6.12e-17 to 2.22e-16. Keep translations exact.
            if (actual != expected && !(editorRoundoff && i / 4 < 3 && i % 4 < 3 &&
                Math.Abs(actual) <= 1e-15 && Math.Abs(expected) <= 1e-15 && Math.Abs(actual - expected) <= 1e-15))
                throw new McpException("CH_MATRIX_MISMATCH");
        }
        matrixPending = true;
    }

    internal void Begin()
    {
        if (!matrixPending) throw new McpException("CH_MATRIX_ORDER");
        matrixPending = false;
        if (Hulls.Count >= 256) throw new McpException("CH_CONTACT_LIMIT");
        vertices.Clear();
        triangles.Clear();
    }

    internal void Vertex(ReadOnlySpan<byte> data)
    {
        if (vertices.Count >= 256) throw new McpException("CH_CONTACT_LIMIT");
        vertices.Add([BinaryPrimitives.ReadDoubleLittleEndian(data),
            BinaryPrimitives.ReadDoubleLittleEndian(data[8..]), BinaryPrimitives.ReadDoubleLittleEndian(data[16..])]);
    }

    internal void Triangle(int a, int b, int c)
    {
        if (triangles.Count >= 512) throw new McpException("CH_CONTACT_LIMIT");
        triangles.Add([a, b, c]);
    }

    internal void End() => Hulls.Add(new([.. vertices], [.. triangles]));

    internal static HullContact.Hull[] Decode(byte[] ch, double[] osdMatrix, CancellationToken token)
    {
        var geometry = new ChGeometry(osdMatrix);
        try { ChStream.Read(ch, token, geometry); }
        catch (InvalidDataException) { throw new McpException("CH_INVALID"); }
        if (geometry.matrixPending) throw new McpException("CH_MATRIX_ORDER");
        return [.. geometry.Hulls];
    }
}
