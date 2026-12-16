using Vector = MachineMakerMcp.HullContact.Vector;

namespace MachineMakerMcp;

internal static class ChStandaloneStream
{
    private enum Command : byte
    {
        Begin = 0, Matrix = 1, End = 2, Vertex = 3, Box = 4, Triangle = 5, Volume = 6, Center = 7, MeshId = 8, Preset = 9
    }

    internal static byte[] Write(IReadOnlyList<HullContact.Hull> hulls, double[] matrix, int preset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        ReadOnlySpan<byte> title = "CH stream file (version 1.00)"u8;
        writer.Write((byte)title.Length);
        writer.Write(title);
        writer.Write(new byte[100 - title.Length]);
        writer.Write(1);
        writer.Write((byte)Command.Preset);
        writer.Write(preset);

        for (int i = 0; i < hulls.Count; i++)
            WriteHull(writer, hulls[i], matrix, i, token);
        return buffer.ToArray();
    }

    private static void WriteHull(BinaryWriter writer, HullContact.Hull hull, double[] matrix, int meshId, CancellationToken token)
    {
        // The header preserves the OSD matrix bit for bit. Vertex records already include its placement.
        writer.Write((byte)Command.Matrix);
        for (int col = 0; col < 4; col++)
            for (int row = 0; row < 4; row++)
                writer.Write(matrix[4 * row + col]);
        writer.Write((byte)Command.Begin);
        writer.Write((byte)Command.MeshId);
        writer.Write(meshId);

        foreach (var vertex in hull.Vertices)
        {
            token.ThrowIfCancellationRequested();
            writer.Write((byte)Command.Vertex);
            foreach (double value in vertex) writer.Write(value);
        }

        var points = hull.Vertices.Select(p => new Vector(p[0], p[1], p[2])).ToArray();
        Vector origin = points[0];
        Vector weightedCenter = default;
        double sixVolume = 0;
        foreach (var indices in hull.Triangles)
        {
            token.ThrowIfCancellationRequested();
            writer.Write((byte)Command.Triangle);
            foreach (int index in indices) writer.Write(index);
            Vector a = points[indices[0]] - origin, b = points[indices[1]] - origin, c = points[indices[2]] - origin;
            double sixTetraVolume = a.Dot(b.Cross(c));
            sixVolume += sixTetraVolume;
            weightedCenter += (a + b + c) * (sixTetraVolume / 4);
        }
        Vector center = origin + weightedCenter / sixVolume;
        if (!(Math.Abs(sixVolume) > 0) || !double.IsFinite(sixVolume) || !center.IsFinite)
            throw new InvalidDataException("CH hull mass properties exceed the supported numeric range.");

        writer.Write((byte)Command.Volume);
        writer.Write(Math.Abs(sixVolume) / 6);
        writer.Write((byte)Command.Center);
        writer.Write(center.X);
        writer.Write(center.Y);
        writer.Write(center.Z);
        writer.Write((byte)Command.Box);
        for (int axis = 0; axis < 3; axis++) writer.Write(hull.Vertices.Min(p => p[axis]));
        for (int axis = 0; axis < 3; axis++) writer.Write(hull.Vertices.Max(p => p[axis]));
        writer.Write(0d);
        writer.Write(0d);
        writer.Write((byte)Command.End);
    }
}
