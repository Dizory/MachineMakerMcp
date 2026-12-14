using System.Buffers.Binary;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class StepFacetImage
{
    private const int HeaderSize = 101;
    private const int TriangleSize = 4 * (1 + 3 * sizeof(float));
    private const double CoordinateToleranceMm = 0.001;
    private const double RelativeAreaTolerance = 1e-12;
    private const double MinimumNormalDot = 0.999999;

    internal static byte[] Encode(StepFacets.Part part, CancellationToken token, double[][]? points = null)
    {
        token.ThrowIfCancellationRequested();
        ReadOnlySpan<byte> title = "OpenGL stream file (version 2.00)"u8;
        var image = new byte[HeaderSize + sizeof(int) + 1 + 16 * sizeof(double)
            + 1 + sizeof(int) + part.Triangles.Length * TriangleSize + 1];
        image[0] = (byte)title.Length;
        title.CopyTo(image.AsSpan(1));
        int offset = HeaderSize;
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(offset), 2);
        offset += sizeof(int);
        image[offset++] = 7;
        for (int i = 0; i < 16; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(image.AsSpan(offset), i % 5 == 0 ? 1d : 0d);
            offset += sizeof(double);
        }

        image[offset++] = 0;
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(offset), 4);
        offset += sizeof(int);

        Span<double> original = stackalloc double[9];
        Span<double> rounded = stackalloc double[9];
        Span<double> originalNormal = stackalloc double[3];
        Span<double> roundedNormal = stackalloc double[3];
        int pointIndex = 0;
        foreach (var triangle in part.Triangles)
        {
            token.ThrowIfCancellationRequested();
            for (int vertex = 0; vertex < 3; vertex++)
            {
                for (int axis = 0; axis < 3; axis++)
                {
                    int index = 3 * vertex + axis;
                    double coordinate = triangle.Points[vertex][axis];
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

            WriteVector(2, roundedNormal);
            for (int vertex = 0; vertex < 3; vertex++)
            {
                var point = points == null ? null : new double[3];
                WriteVector(3, rounded.Slice(3 * vertex, 3), point);
                if (points != null) points[pointIndex++] = point!;
            }
        }

        image[offset] = 1;
        return image;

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
