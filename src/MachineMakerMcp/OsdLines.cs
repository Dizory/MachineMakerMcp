using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace MachineMakerMcp;

// Accumulate during the validated OSD record walk. Each Begin resets the vertex index.
internal sealed class OsdLines
{
    private int blocks, lineVertices, surfaceVertices, segments, coincident;
    private int emptyBlocks, unpairedVertices, singlePointPaths, snapLineRecords;
    private Vector3 first, previous;
    private Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);

    internal void AddSnapLine() => snapLineRecords++;

    private void AddSegment(Vector3 a, Vector3 b)
    {
        segments++;
        if (a == b) coincident++;
    }

    internal void AddVertex(int mode, int index, ReadOnlySpan<byte> payload)
    {
        if (mode == 0) throw new InvalidDataException("Vertex outside a primitive");
        var point = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(payload),
            BinaryPrimitives.ReadSingleLittleEndian(payload[4..]),
            BinaryPrimitives.ReadSingleLittleEndian(payload[8..]));
        if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z))
            throw new InvalidDataException("Nonfinite OSD vertex");
        if (mode >= 4)
        {
            surfaceVertices++;
            return;
        }
        lineVertices++;
        min = Vector3.Min(min, point);
        max = Vector3.Max(max, point);
        if (index == 0) first = point;
        else if (mode != 1 || index % 2 == 1) AddSegment(previous, point);
        previous = point;
    }

    internal void EndBlock(int mode, int count)
    {
        if (mode >= 4) return;
        blocks++;
        if (count == 0) emptyBlocks++;
        else if (mode == 1) unpairedVertices += count % 2;
        else if (count == 1) singlePointPaths++;
        else if (mode == 2) AddSegment(previous, first);
    }

    internal string Report(bool metadataOnly)
    {
        // Widen before subtraction so the extent of two opposite finite floats stays finite.
        static double[] Coordinates(Vector3 v) => [v.X, v.Y, v.Z];
        return JsonSerializer.Serialize(new
        {
            schema = "mm.osd-lines/1", metadataOnly, blocks, lineVertices, surfaceVertices,
            segments, coincident, emptyBlocks, unpairedVertices, singlePointPaths, snapLineRecords,
            frame = "osd-local", units = "unknown",
            bounds = lineVertices == 0 ? null : new
            {
                min = Coordinates(min), max = Coordinates(max),
                extent = new[] { (double)max.X - min.X, (double)max.Y - min.Y, (double)max.Z - min.Z }
            }
        });
    }
}
