using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace MachineMakerMcp;

internal static class OsdExchange
{
    private const int Start = 105, MatrixSize = 1 + 16 * sizeof(double);
    private const double BoundsTolerance = 0.001;

    internal sealed record Summary(string sha256, string payloadSha256, double[] matrixRowMajor,
        bool metadataOnly, int surfaceVertices, int snapCount, double[]? min, double[]? max);

    internal static string Compare(byte[] before, byte[] after, CancellationToken token)
    {
        var first = Read(before, token, out int a);
        var second = Read(after, token, out int b);
        var sourceOrder = OsdSurfaceOrder.Measure(before, a, first.matrixRowMajor, token);
        var resultOrder = OsdSurfaceOrder.Measure(after, b, second.matrixRowMajor, token);
        var beforeSnaps = OsdSnaps.Scan(before, a, first, token);
        var afterSnaps = OsdSnaps.Scan(after, b, second, token);
        bool sameBytes = before.AsSpan().SequenceEqual(after);
        double? maxBoundsDelta = null;
        bool? boundsMatch = null;
        if (first.min is { } firstMin && second.min is { } secondMin)
        {
            double delta = 0;
            for (int axis = 0; axis < 3; axis++)
            {
                delta = Math.Max(delta, Math.Abs(firstMin[axis] - secondMin[axis]));
                delta = Math.Max(delta, Math.Abs(first.max![axis] - second.max![axis]));
            }
            if (!double.IsFinite(delta))
                throw new InvalidDataException("OSD bounds difference exceeds the numeric range.");
            maxBoundsDelta = delta;
            boundsMatch = delta <= BoundsTolerance;
        }
        else if (first.surfaceVertices != second.surfaceVertices)
        {
            boundsMatch = false;
        }

        token.ThrowIfCancellationRequested();
        return JsonSerializer.Serialize(new
        {
            schema = "mm.osd-exchange/1",
            before = first,
            after = second,
            sameBytes,
            samePayload = before.AsSpan(a + MatrixSize).SequenceEqual(after.AsSpan(b + MatrixSize)),
            sameMatrix = before.AsSpan(a + 1, 16 * sizeof(double))
                .SequenceEqual(after.AsSpan(b + 1, 16 * sizeof(double))),
            boundsTolerance = BoundsTolerance, frame = "osd-placed", units = "unknown",
            boundsMatch,
            maxBoundsDelta,
            beforeSurface = sourceOrder,
            afterSurface = resultOrder,
            sameOrderedSurfaceF32 = sourceOrder.OrderedSha256 == null || resultOrder.OrderedSha256 == null
                ? (bool?)null : sourceOrder.OrderedSha256 == resultOrder.OrderedSha256,
            emptyPreserved = first.metadataOnly && second.metadataOnly && sameBytes,
            snapCountChanged = first.snapCount != second.snapCount,
            beforeSnaps,
            afterSnaps,
            sameRawSnaps = first.snapCount == 0 && second.snapCount == 0
                ? (bool?)null : beforeSnaps.RawSha256 == afterSnaps.RawSha256,
            sameOrderedPlacedSnaps = OsdSnaps.SamePlaced(beforeSnaps, afterSnaps),
            topologyChecked = false
        }, JsonSerializerOptions.Web);
    }

    internal static Summary Read(ReadOnlySpan<byte> data, CancellationToken token, out int matrixOffset,
        List<OsdSnaps.Sample>? samples = null)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length < Start + MatrixSize || !HasSupportedHeader(data[..100]))
            throw new InvalidDataException("Expected an OSD v2 header.");
        // Our STEP writer uses Matrix directly. The plugins write Box then Matrix.
        matrixOffset = data[Start] == 6 ? MachineTools.NextRecord(data, Start) : Start;
        if (data[matrixOffset] != 7) throw new InvalidDataException("Missing initial OSD Matrix.");
        int payloadOffset = MachineTools.NextRecord(data, matrixOffset);

        bool metadataOnly = MachineTools.IsMetadataOnly(data, new OsdLines(), token);
        // The last 16 bytes of Box are opaque. Only the six bounds are known doubles.
        if (matrixOffset != Start) ValidateDoubles(data.Slice(Start + 1, 6 * sizeof(double)));
        var matrix = new double[16];
        for (int row = 0; row < 4; row++)
        {
            for (int col = 0; col < 4; col++)
            {
                int offset = matrixOffset + 1 + (4 * col + row) * sizeof(double);
                matrix[4 * row + col] = ReadFiniteDouble(data[offset..]);
            }
        }
        if (matrix[12] != 0 || matrix[13] != 0 || matrix[14] != 0 || matrix[15] != 1)
            throw new InvalidDataException("Expected an affine OSD Matrix.");

        int mode = 0, surfaceVertices = 0, snapCount = 0;
        double[] min = [double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity];
        double[] max = [double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity];
        for (int offset = payloadOffset; offset < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int end = MachineTools.NextRecord(data, offset);
            ReadOnlySpan<byte> payload = data[(offset + 1)..end];
            switch (data[offset])
            {
                case 0:
                    mode = BinaryPrimitives.ReadInt32LittleEndian(payload);
                    break;
                case 1:
                    mode = 0;
                    break;
                case 2:
                case 4:
                    for (int i = 0; i < payload.Length; i += sizeof(float))
                    {
                        if (!float.IsFinite(BinaryPrimitives.ReadSingleLittleEndian(payload[i..])))
                            throw new InvalidDataException("Nonfinite OSD normal or color.");
                    }
                    break;
                case 3 when mode is >= 4 and <= 6:
                    double x = BinaryPrimitives.ReadSingleLittleEndian(payload);
                    double y = BinaryPrimitives.ReadSingleLittleEndian(payload[4..]);
                    double z = BinaryPrimitives.ReadSingleLittleEndian(payload[8..]);
                    for (int axis = 0; axis < 3; axis++)
                    {
                        int row = 4 * axis;
                        double point = matrix[row] * x + matrix[row + 1] * y + matrix[row + 2] * z +
                            matrix[row + 3];
                        if (!double.IsFinite(point))
                            throw new InvalidDataException("Nonfinite OSD surface position after applying Matrix.");
                        min[axis] = Math.Min(min[axis], point);
                        max[axis] = Math.Max(max[axis], point);
                    }
                    surfaceVertices++;
                    break;
                case 6:
                case 7:
                    throw new InvalidDataException("Repeated OSD Box or Matrix.");
                case 8:
                case 9:
                case 10:
                    ValidateDoubles(payload);
                    OsdSnaps.Capture(samples, snapCount, offset, data[offset], payload);
                    snapCount++;
                    break;
            }
            offset = end;
        }

        token.ThrowIfCancellationRequested();
        return new Summary(Convert.ToHexStringLower(SHA256.HashData(data)),
            Convert.ToHexStringLower(SHA256.HashData(data[payloadOffset..])), matrix, metadataOnly,
            surfaceVertices, snapCount, surfaceVertices == 0 ? null : min, surfaceVertices == 0 ? null : max);
    }

    private static bool HasSupportedHeader(ReadOnlySpan<byte> header) =>
        header.StartsWith("+SprutCAM: OpenGL stream file (version 2.00)"u8) ||
        header.StartsWith("+ The CAM: OpenGL stream file (version 2.00)"u8) ||
        header.StartsWith("!OpenGL stream file (version 2.00)"u8);

    private static void ValidateDoubles(ReadOnlySpan<byte> payload)
    {
        for (int offset = 0; offset < payload.Length; offset += sizeof(double))
            ReadFiniteDouble(payload[offset..]);
    }

    private static double ReadFiniteDouble(ReadOnlySpan<byte> payload)
    {
        double value = BinaryPrimitives.ReadDoubleLittleEndian(payload);
        if (!double.IsFinite(value))
            throw new InvalidDataException("Nonfinite OSD numeric value.");
        return value;
    }
}
