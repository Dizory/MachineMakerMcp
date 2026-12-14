using System.Buffers.Binary;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed record OsdMesh(double[][] Vertices, int[][] Triangles)
{
    internal const int Limit = 100_000;

    internal static OsdMesh Decode(byte[] data, bool placed, CancellationToken token)
    {
        var summary = OsdExchange.Read(data, token, out int matrixOffset);
        double[] matrix = summary.matrixRowMajor;
        var indices = new Dictionary<(double X, double Y, double Z), int>();
        var vertices = new List<double[]>();
        var triangles = new List<int[]>();
        int mode = 0, count = 0, first = 0, penultimate = 0, previous = 0;
        for (int offset = matrixOffset + 129; offset < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int end = MachineTools.NextRecord(data, offset);
            ReadOnlySpan<byte> payload = data.AsSpan(offset + 1, end - offset - 1);
            switch (data[offset])
            {
                case 0:
                    mode = BinaryPrimitives.ReadInt32LittleEndian(payload);
                    count = first = penultimate = previous = 0;
                    break;
                case 1:
                    mode = 0;
                    break;
                case 3 when mode is >= 4 and <= 6:
                    double x = BinaryPrimitives.ReadSingleLittleEndian(payload);
                    double y = BinaryPrimitives.ReadSingleLittleEndian(payload[4..]);
                    double z = BinaryPrimitives.ReadSingleLittleEndian(payload[8..]);
                    (double X, double Y, double Z) point = placed
                        ? (Transform(matrix, 0, x, y, z), Transform(matrix, 4, x, y, z),
                            Transform(matrix, 8, x, y, z))
                        : (x, y, z);
                    if (!indices.TryGetValue(point, out int index))
                    {
                        index = vertices.Count;
                        indices.Add(point, index);
                        vertices.Add([point.X, point.Y, point.Z]);
                    }

                    if (count == 0) first = index;
                    if (count >= 2 && (mode != 4 || count % 3 == 2))
                    {
                        if (triangles.Count == Limit)
                            throw new McpException("OSD_MESH_LIMIT");
                        // Strip winding follows vertex order, including repeated indices.
                        triangles.Add(mode switch
                        {
                            5 when count % 2 != 0 => [previous, penultimate, index],
                            6 => [first, previous, index],
                            _ => [penultimate, previous, index]
                        });
                    }
                    penultimate = previous;
                    previous = index;
                    count++;
                    break;
            }
            offset = end;
        }

        return new OsdMesh([.. vertices], [.. triangles]);
    }

    private static double Transform(double[] matrix, int row, double x, double y, double z) =>
        matrix[row] * x + matrix[row + 1] * y + matrix[row + 2] * z + matrix[row + 3];
}
