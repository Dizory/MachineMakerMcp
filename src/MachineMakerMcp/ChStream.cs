using System.Buffers.Binary;

namespace MachineMakerMcp;

internal static class ChStream
{
    private const int VersionOffset = 101;
    private const int RecordsOffset = VersionOffset + sizeof(int);
    private const int MaxBytes = 128 * 1024 * 1024;

    internal sealed record Summary(int Version, int Mode, int Hulls, int Vertices, int Triangles);

    internal static Summary Read(ReadOnlySpan<byte> data, CancellationToken token, ChGeometry? geometry = null)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length is < RecordsOffset or > MaxBytes || data[0] >= VersionOffset ||
            data.Slice(1, data[0]).IndexOf("CH stream file (version 1.00)"u8) < 0)
            throw new InvalidDataException("Expected a CH v1 header within the supported size limit.");

        int version = BinaryPrimitives.ReadInt32LittleEndian(data[VersionOffset..]);
        if (version != 1) throw new InvalidDataException("Unsupported CH version.");

        // The v1 reader defaults to pmMedium when PMode is absent.
        int mode = 2, hulls = 0, vertices = 0, triangles = 0;
        int hullVertices = 0, hullTriangles = 0, maxIndex = -1;
        bool inHull = false;
        for (int offset = RecordsOffset; offset < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            var command = (Command)data[offset++];
            int size = command switch
            {
                Command.Begin or Command.End => 0,
                Command.Matrix => 16 * sizeof(double),
                Command.Vertex or Command.Center => 3 * sizeof(double),
                Command.Box => 8 * sizeof(double),
                Command.Triangle => 3 * sizeof(int),
                Command.Volume => sizeof(double),
                Command.MeshId or Command.PMode => sizeof(int),
                _ => throw new InvalidDataException($"Unknown CH command {(byte)command}.")
            };
            if (size > data.Length - offset) throw new InvalidDataException($"Truncated CH {command} record.");
            ReadOnlySpan<byte> payload = data.Slice(offset, size);
            offset += size;

            if (!inHull && command is not (Command.Begin or Command.End or Command.Matrix or Command.PMode))
                throw new InvalidDataException($"CH {command} record outside a hull.");

            switch (command)
            {
                case Command.Begin:
                    if (inHull) throw new InvalidDataException("Nested CH hull.");
                    geometry?.Begin();
                    inHull = true;
                    hullVertices = 0;
                    hullTriangles = 0;
                    maxIndex = -1;
                    break;
                case Command.End:
                    if (!inHull || hullVertices == 0 || hullTriangles == 0)
                        throw new InvalidDataException("CH End requires a hull with vertices and triangles.");
                    if (maxIndex >= hullVertices)
                        throw new InvalidDataException("CH triangle index outside its hull.");
                    geometry?.End();
                    inHull = false;
                    hulls++;
                    vertices += hullVertices;
                    triangles += hullTriangles;
                    break;
                case Command.Vertex:
                    ValidateDoubles(payload, command);
                    geometry?.Vertex(payload);
                    hullVertices++;
                    break;
                case Command.Matrix:
                    ValidateDoubles(payload, command);
                    geometry?.Matrix(payload, inHull);
                    break;
                case Command.Volume:
                case Command.Center:
                    ValidateDoubles(payload, command);
                    break;
                case Command.Box:
                    // CHFileReader only reads these six bounds. The last 16 bytes are opaque.
                    ValidateDoubles(payload[..(6 * sizeof(double))], command);
                    break;
                case Command.Triangle:
                    int a = BinaryPrimitives.ReadInt32LittleEndian(payload);
                    int b = BinaryPrimitives.ReadInt32LittleEndian(payload[4..]);
                    int c = BinaryPrimitives.ReadInt32LittleEndian(payload[8..]);
                    if (a < 0 || b < 0 || c < 0 || a == b || b == c || c == a)
                        throw new InvalidDataException("Invalid CH triangle indices.");
                    geometry?.Triangle(a, b, c);
                    maxIndex = Math.Max(maxIndex, Math.Max(a, Math.Max(b, c)));
                    hullTriangles++;
                    break;
                case Command.PMode:
                    mode = BinaryPrimitives.ReadInt32LittleEndian(payload);
                    if (mode is < 0 or > 4) throw new InvalidDataException("Unsupported CH preset mode.");
                    break;
            }
        }

        token.ThrowIfCancellationRequested();
        if (inHull || hulls == 0) throw new InvalidDataException("CH requires complete hull geometry.");
        return new Summary(version, mode, hulls, vertices, triangles);
    }

    private static void ValidateDoubles(ReadOnlySpan<byte> payload, Command command)
    {
        for (int offset = 0; offset < payload.Length; offset += sizeof(double))
        {
            if (!double.IsFinite(BinaryPrimitives.ReadDoubleLittleEndian(payload[offset..])))
                throw new InvalidDataException($"Nonfinite CH {command} value.");
        }
    }

    private enum Command : byte
    {
        Begin = 0,
        Matrix = 1,
        End = 2,
        Vertex = 3,
        Box = 4,
        Triangle = 5,
        Volume = 6,
        Center = 7,
        MeshId = 8,
        PMode = 9
    }
}
