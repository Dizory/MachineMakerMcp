using System.Buffers.Binary;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class StepFacetImage
{
    private const int HeaderSize = 101;
    private const int TriangleOffset = HeaderSize + sizeof(int) + 1 + 16 * sizeof(double) + 1 + sizeof(int);
    private const int VectorSize = 1 + 3 * sizeof(float);
    private const int TriangleSize = 4 * VectorSize;
    private const byte End = 1;
    private const byte Normal = 2;
    private const byte Vertex = 3;
    private const double CoordinateToleranceMm = 0.001;
    private const double RelativeAreaTolerance = 1e-12;
    private const double MinimumNormalDot = 0.999999;

    internal static byte[] Encode(StepFacets.Part part, CancellationToken token, double[][]? points = null, System.Numerics.Vector3[]? colors = null)
    {
        token.ThrowIfCancellationRequested();
        int changes = 0;
        if (colors != null)
        {
            if (colors.Length != part.Triangles.Length) throw new InvalidDataException();
            for (int k = 0; k < colors.Length; k++)
                if (k == 0 || colors[k] != colors[k - 1]) changes++;
        }
        return EncodeCore(part.Triangles.Length, i => part.Triangles[i].Points, () => colors, changes, token, points).Array!;
    }

    // Read one triangle at a time from the geometry process. No managed object graph per face.
    internal static ArraySegment<byte> EncodeKernel(BinaryReader input, int count, StepStyles.Model look)
    {
        double[][] triangle = [new double[3], new double[3], new double[3]];
        return EncodeCore(count, i =>
        {
            look.Add(i, input.ReadUInt64(), input.ReadUInt64(), input.ReadUInt64());
            foreach (var vertex in triangle)
                for (int j = 0; j < 3; j++) vertex[j] = input.ReadDouble();
            return triangle;
        }, () => look.Colors, count, default, null, streaming: true);
    }

    private static ArraySegment<byte> EncodeCore(int count, Func<int, double[][]> face,
        Func<System.Numerics.Vector3[]?> palette, int changes, CancellationToken token, double[][]? points,
        bool streaming = false)
    {
        var image = new byte[checked(TriangleOffset + count * TriangleSize + 1 + changes * VectorSize)];
        WriteHeader(image.AsSpan(0, TriangleOffset));
        int offset = TriangleOffset;

        Span<double> original = stackalloc double[9];
        Span<double> rounded = stackalloc double[9];
        Span<double> originalNormal = stackalloc double[3];
        Span<double> roundedNormal = stackalloc double[3];
        int pointIndex = 0;
        for (int faceIndex = 0; faceIndex < count; faceIndex++)
        {
            token.ThrowIfCancellationRequested();
            var vertices = face(faceIndex);
            var colors = palette();
            for (int vertex = 0; vertex < 3; vertex++)
            {
                for (int axis = 0; axis < 3; axis++)
                {
                    int index = 3 * vertex + axis;
                    double coordinate = vertices[vertex][axis];
                    float single = (float)coordinate;
                    if (!float.IsFinite(single) || Math.Abs(coordinate - single) > CoordinateToleranceMm)
                        throw new McpException("STEP_FACET_PRECISION");
                    original[index] = coordinate;
                    rounded[index] = single;
                }
            }

            UnitNormal(rounded, roundedNormal);
            UnitNormal(original, originalNormal);
            if (Dot(originalNormal, roundedNormal) < MinimumNormalDot)
                throw new McpException("STEP_FACET_PRECISION");

            // A colour first seen midway through the stream implies white on the preceding faces.
            if (streaming && faceIndex == 0 && colors == null)
                WriteVector(4, [1d, 1d, 1d]);
            else if (colors != null && (faceIndex == 0 || colors[faceIndex] != colors[faceIndex - 1]))
            {
                var rgb = colors[faceIndex];
                WriteVector(4, [rgb.X, rgb.Y, rgb.Z]);
            }
            WriteVector(Normal, roundedNormal);
            for (int vertex = 0; vertex < 3; vertex++)
            {
                var point = points == null ? null : new double[3];
                WriteVector(Vertex, rounded.Slice(3 * vertex, 3), point);
                if (points != null) points[pointIndex++] = point!;
            }
        }

        image[offset] = End;
        int skip = streaming && palette() == null ? VectorSize : 0;
        if (skip > 0) WriteHeader(image.AsSpan(skip, TriangleOffset));
        return new ArraySegment<byte>(image, skip, offset + 1 - skip);

        void WriteVector(byte command, ReadOnlySpan<double> vector, double[]? point = null)
        {
            image[offset++] = command;
            for (int axis = 0; axis < vector.Length; axis++)
            {
                float single = (float)vector[axis];
                if (single == 0f) single = 0f;
                BinaryPrimitives.WriteSingleLittleEndian(image.AsSpan(offset), single);
                if (point != null) point[axis] = single;
                offset += sizeof(float);
            }
        }
    }

    internal static byte[] Combine(IReadOnlyList<byte[]> images, double[] localMatrixRowMajor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (images is null || images.Count is < 1 or > StepFacets.MaxParts)
            throw new InvalidDataException("Expected 1 to 256 STEP facet images.");

        Span<byte> header = stackalloc byte[TriangleOffset];
        WriteHeader(header);
        int totalTriangles = 0;
        foreach (byte[] image in images)
        {
            token.ThrowIfCancellationRequested();
            if (image is null || image.Length < TriangleOffset + TriangleSize + 1)
                throw new InvalidDataException("Incomplete STEP facet image.");

            int payloadLength = image.Length - TriangleOffset - 1;
            if (payloadLength % TriangleSize != 0 || !image.AsSpan(0, TriangleOffset).SequenceEqual(header) ||
                image[^1] != End)
                throw new InvalidDataException("Invalid STEP facet header, triangle stream size, or end command.");

            totalTriangles += payloadLength / TriangleSize;
            if (totalTriangles > StepFacets.MaxTriangles)
                throw new InvalidDataException("Combined STEP facet images exceed 4096 triangles.");

            for (int offset = TriangleOffset; offset < image.Length - 1; offset += TriangleSize)
            {
                token.ThrowIfCancellationRequested();
                if (image[offset] != Normal || image[offset + VectorSize] != Vertex ||
                    image[offset + 2 * VectorSize] != Vertex || image[offset + 3 * VectorSize] != Vertex)
                    throw new InvalidDataException("Invalid STEP facet triangle commands.");
            }
        }

        var combined = new byte[TriangleOffset + totalTriangles * TriangleSize + 1];
        header.CopyTo(combined);
        int destination = TriangleOffset;
        foreach (byte[] image in images)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> payload = image.AsSpan(TriangleOffset, image.Length - TriangleOffset - 1);
            payload.CopyTo(combined.AsSpan(destination));
            destination += payload.Length;
        }
        combined[^1] = End;

        byte[] placed = StepImage.Place(combined, localMatrixRowMajor);
        StepImage.Verify(combined, placed, localMatrixRowMajor);
        token.ThrowIfCancellationRequested();
        return placed;
    }

    private static void WriteHeader(Span<byte> header)
    {
        header.Clear();
        ReadOnlySpan<byte> title = "OpenGL stream file (version 2.00)"u8;
        header[0] = (byte)title.Length;
        title.CopyTo(header[1..]);
        int offset = HeaderSize;
        BinaryPrimitives.WriteInt32LittleEndian(header[offset..], 2);
        offset += sizeof(int);
        header[offset++] = 7;
        for (int i = 0; i < 16; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(header[offset..], i % 5 == 0 ? 1d : 0d);
            offset += sizeof(double);
        }

        header[offset++] = 0;
        BinaryPrimitives.WriteInt32LittleEndian(header[offset..], 4);
    }

    private static void UnitNormal(ReadOnlySpan<double> points, Span<double> normal)
    {
        Span<double> ab = stackalloc double[3];
        Span<double> ac = stackalloc double[3];
        double extent = 0;
        for (int axis = 0; axis < 3; axis++)
        {
            ab[axis] = points[3 + axis] - points[axis];
            ac[axis] = points[6 + axis] - points[axis];
            extent = Math.Max(extent, Math.Max(Math.Abs(ab[axis]), Math.Abs(ac[axis])));
        }

        normal[0] = ab[1] * ac[2] - ab[2] * ac[1];
        normal[1] = ab[2] * ac[0] - ab[0] * ac[2];
        normal[2] = ab[0] * ac[1] - ab[1] * ac[0];
        double scale = Math.Max(Math.Abs(normal[0]), Math.Max(Math.Abs(normal[1]), Math.Abs(normal[2])));
        if (scale == 0)
            throw new McpException("STEP_FACET_PRECISION");

        for (int axis = 0; axis < 3; axis++)
            normal[axis] /= scale;
        double length = Math.Sqrt(Dot(normal, normal));
        if (scale / extent / extent * length <= RelativeAreaTolerance)
            throw new McpException("STEP_FACET_PRECISION");

        for (int axis = 0; axis < 3; axis++)
            normal[axis] /= length;
    }

    private static double Dot(ReadOnlySpan<double> a, ReadOnlySpan<double> b) =>
        a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
}
