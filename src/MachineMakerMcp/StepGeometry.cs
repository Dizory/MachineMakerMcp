using System.Buffers.Binary;

namespace MachineMakerMcp;

internal sealed record StepGeometry(int SurfaceVertices, int LineVertices,
    double[] Min, double[] Max, double[] Extent, double[][] Points)
{
    internal static StepGeometry Measure(ReadOnlySpan<byte> data)
    {
        const int headerSize = 105;
        if (data.Length < headerSize ||
            data[..100].IndexOf("OpenGL stream file (version 2.00)"u8) < 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(data[101..]) != 2)
            throw new InvalidDataException("Expected an OSD v2 header.");

        int mode = 0, blockVertices = 0, surfaceVertices = 0, lineVertices = 0;
        bool hasMatrix = false;
        var points = new HashSet<(double X, double Y, double Z)>();
        for (int offset = headerSize; offset < data.Length;)
        {
            int end = MachineTools.NextRecord(data, offset);
            ReadOnlySpan<byte> payload = data[(offset + 1)..end];
            switch (data[offset])
            {
                case 0:
                    int nextMode = BinaryPrimitives.ReadInt32LittleEndian(payload);
                    if (mode != 0 || nextMode is not (2 or 3 or 4 or 6))
                        throw new InvalidDataException("Unexpected OSD primitive.");
                    mode = nextMode;
                    blockVertices = 0;
                    break;
                case 1:
                    // Version 19 ends the triangle mesh with an empty mode-2 line loop.
                    if (mode == 0 || (mode == 2 && blockVertices == 1) ||
                        (mode == 3 && blockVertices < 2) || (mode >= 4 && blockVertices < 3) ||
                        (mode == 4 && blockVertices % 3 != 0))
                        throw new InvalidDataException("Invalid OSD primitive vertex count.");
                    mode = 0;
                    break;
                case 3:
                    if (mode == 0)
                        throw new InvalidDataException("OSD vertex outside a primitive.");
                    var point = (
                        X: (double)BinaryPrimitives.ReadSingleLittleEndian(payload),
                        Y: (double)BinaryPrimitives.ReadSingleLittleEndian(payload[4..]),
                        Z: (double)BinaryPrimitives.ReadSingleLittleEndian(payload[8..]));
                    if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || !double.IsFinite(point.Z))
                        throw new InvalidDataException("Nonfinite OSD vertex.");

                    blockVertices++;
                    if (mode < 4)
                        lineVertices++;
                    else
                        surfaceVertices++;
                    points.Add(point);
                    if (surfaceVertices > 24 || lineVertices > 28 || points.Count > 10)
                        throw new InvalidDataException("Unexpected OSD geometry profile.");
                    break;
                case 7:
                    if (hasMatrix)
                        throw new InvalidDataException("Multiple OSD matrices.");
                    for (int index = 0; index < 16; index++)
                    {
                        double expected = index % 5 == 0 ? 1 : 0;
                        if (BinaryPrimitives.ReadDoubleLittleEndian(payload[(index * sizeof(double))..]) != expected)
                            throw new InvalidDataException("Expected an identity OSD matrix.");
                    }
                    hasMatrix = true;
                    break;
            }
            offset = end;
        }

        if (mode != 0 || !hasMatrix)
            throw new InvalidDataException("Expected a complete OSD mesh with an explicit identity matrix.");
        if ((surfaceVertices, lineVertices, points.Count) is not ((12, 0, 4) or (24, 28, 10)))
            throw new InvalidDataException("Unexpected OSD geometry profile.");

        double[] min = [points.Min(p => p.X), points.Min(p => p.Y), points.Min(p => p.Z)];
        double[] max = [points.Max(p => p.X), points.Max(p => p.Y), points.Max(p => p.Z)];
        double[] extent = [max[0] - min[0], max[1] - min[1], max[2] - min[2]];
        double[][] orderedPoints = points.OrderBy(p => p.X).ThenBy(p => p.Y).ThenBy(p => p.Z)
            .Select(p => new[] { p.X, p.Y, p.Z }).ToArray();
        return new StepGeometry(surfaceVertices, lineVertices, min, max, extent, orderedPoints);
    }
}
