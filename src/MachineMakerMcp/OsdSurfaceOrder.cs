using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MachineMakerMcp;

internal static class OsdSurfaceOrder
{
    internal sealed record Result(int TriangleCount, int? DegenerateCount, string? OrderedSha256, string? ShadeWire = null);

    private const int PointSize = 3 * sizeof(float);
    private const int TriangleSize = 3 * PointSize;

    internal static Result Measure(byte[] data, int matrixOffset, double[] matrixRowMajor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[128 * TriangleSize];
        int mode = 0, count = 0, triangleCount = 0, degenerateCount = 0, buffered = 0;
        bool representable = true;
        // Report the observed two-pass profile separately from triangle validity.
        // Legacy imports may omit markers or concatenate several draw streams.
        int passes = 0;
        bool profile = true;
        Point first = default, penultimate = default, previous = default;
        for (int offset = MachineTools.NextRecord(data, matrixOffset); offset < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int end = MachineTools.NextRecord(data, offset);
            switch (data[offset])
            {
                case 5:
                    profile &= mode == 0 && passes < 2 && data[offset + 1] == 1 - passes;
                    passes++;
                    break;
                case 0:
                    mode = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 1));
                    profile &= passes == (mode >= 4 ? 1 : 2);
                    count = 0;
                    break;
                case 1:
                    mode = 0;
                    break;
                case 3 when mode is >= 4 and <= 6:
                    Point current = representable ? ReadPoint(data.AsSpan(offset + 1), matrixRowMajor) : default;
                    if (count == 0) first = current;
                    if (count >= 2 && (mode != 4 || count % 3 == 2))
                    {
                        triangleCount++;
                        if (representable)
                        {
                            Point a = mode == 6 ? first : penultimate;
                            Point b = previous;
                            // Strip winding follows vertex order, including degenerate triangles.
                            if (mode == 5 && count % 2 != 0) (a, b) = (b, a);
                            representable = a.IsFinite && b.IsFinite && current.IsFinite;
                            if (representable)
                            {
                                if (IsDegenerate(a, b, current)) degenerateCount++;
                                a.Write(buffer[buffered..]);
                                b.Write(buffer[(buffered + PointSize)..]);
                                current.Write(buffer[(buffered + 2 * PointSize)..]);
                                buffered += TriangleSize;
                                if (buffered == buffer.Length)
                                {
                                    hash.AppendData(buffer);
                                    buffered = 0;
                                }
                            }
                        }
                    }
                    penultimate = previous;
                    previous = current;
                    count++;
                    break;
            }
            offset = end;
        }

        token.ThrowIfCancellationRequested();
        string shadeWire = passes == 0 ? "missing" : passes == 2 && profile ? "paired" : "nonstandard";
        if (!representable) return new Result(triangleCount, null, null, shadeWire);
        if (triangleCount == 0) return new Result(0, 0, null);
        hash.AppendData(buffer[..buffered]);
        return new Result(triangleCount, degenerateCount, Convert.ToHexStringLower(hash.GetHashAndReset()), shadeWire);
    }

    private static Point ReadPoint(ReadOnlySpan<byte> payload, double[] matrix)
    {
        double x = BinaryPrimitives.ReadSingleLittleEndian(payload);
        double y = BinaryPrimitives.ReadSingleLittleEndian(payload[4..]);
        double z = BinaryPrimitives.ReadSingleLittleEndian(payload[8..]);
        return new Point(Transform(matrix, 0, x, y, z), Transform(matrix, 4, x, y, z),
            Transform(matrix, 8, x, y, z));
    }

    private static float Transform(double[] matrix, int row, double x, double y, double z)
    {
        float value = (float)(matrix[row] * x + matrix[row + 1] * y + matrix[row + 2] * z + matrix[row + 3]);
        return value == 0 ? 0f : value;
    }

    private static bool IsDegenerate(Point a, Point b, Point c) =>
        a == b || a == c || b == c ||
        (Collinear(a.X, a.Y, b.X, b.Y, c.X, c.Y) &&
         Collinear(a.Y, a.Z, b.Y, b.Z, c.Y, c.Z) &&
         Collinear(a.Z, a.X, b.Z, b.X, c.Z, c.X));

    private static bool Collinear(double ax, double ay, double bx, double by, double cx, double cy)
    {
        if ((ax == bx && ax == cx) || (ay == by && ay == cy)) return true;
        double left = (bx - ax) * (cy - ay);
        double right = (by - ay) * (cx - ax);
        if (Math.Abs(left - right) > 1e-15 * (Math.Abs(left) + Math.Abs(right))) return false;

        // Each product of two float32 inputs is exact in double. Keep the rounding
        // residuals when adding these products so cancellation cannot hide a nonzero area.
        ReadOnlySpan<double> terms = stackalloc double[] { ax * by, bx * cy, cx * ay, -ay * bx, -by * cx, -cy * ax };
        Span<double> expansion = stackalloc double[6];
        int length = 0;
        foreach (double term in terms)
        {
            double sum = term;
            int nextLength = 0;
            for (int i = 0; i < length; i++)
            {
                double component = expansion[i];
                double combined = sum + component;
                double roundedComponent = combined - sum;
                double residual = (sum - (combined - roundedComponent)) + (component - roundedComponent);
                if (residual != 0) expansion[nextLength++] = residual;
                sum = combined;
            }
            if (sum != 0) expansion[nextLength++] = sum;
            length = nextLength;
        }
        return length == 0;
    }

    private readonly record struct Point(float X, float Y, float Z)
    {
        internal bool IsFinite => float.IsFinite(X) && float.IsFinite(Y) && float.IsFinite(Z);

        internal void Write(Span<byte> bytes)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes, X);
            BinaryPrimitives.WriteSingleLittleEndian(bytes[sizeof(float)..], Y);
            BinaryPrimitives.WriteSingleLittleEndian(bytes[(2 * sizeof(float))..], Z);
        }
    }
}
