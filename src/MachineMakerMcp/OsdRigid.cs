using System.Buffers.Binary;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class OsdRigid
{
    private static readonly double[] Identity =
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1
    ];

    internal static byte[] Apply(byte[] source, double[] deltaRowMajor, CancellationToken token) =>
        Apply(source, deltaRowMajor, token, out _);

    internal static byte[] Apply(byte[] source, double[] deltaRowMajor, CancellationToken token,
        out OsdExchange.Summary after) =>
        WritePose(source, deltaRowMajor, false, token, out after);

    // A localized assembly pose already includes the input file's Matrix.
    internal static byte[] SetPose(byte[] source, double[] pose, CancellationToken token,
        OsdExchange.SurfaceBounds[]? projections = null) =>
        WritePose(source, pose, true, token, out _, projections);

    private static byte[] WritePose(byte[] source, double[] transform, bool absolute, CancellationToken token,
        out OsdExchange.Summary after, OsdExchange.SurfaceBounds[]? projections = null)
    {
        token.ThrowIfCancellationRequested();
        if (transform is null || !AssemblyTools.IsRigid(transform))
            throw new McpException(absolute ? "OSD_RESULT_MATRIX" : "OSD_DELTA_MATRIX");

        var before = OsdExchange.Read(source, token, out int sourceOffset);
        if (!AssemblyTools.IsRigid(before.matrixRowMajor))
            throw new McpException("OSD_SOURCE_MATRIX");
        var beforeSnaps = OsdSnaps.Scan(source, sourceOffset, before, token);
        if (before.snapCount > 0 && beforeSnaps.PlacedSha256 is null)
            throw new McpException("OSD_SNAP_OVERFLOW");

        var result = (byte[])source.Clone();
        double[] expected = absolute ? transform : before.matrixRowMajor;
        if (!absolute && !transform.AsSpan().SequenceEqual(Identity))
        {
            double[] deltaRowMajor = transform;
            double[] matrix = before.matrixRowMajor;
            expected = new double[16];
            for (int row = 0; row < 4; row++)
            for (int col = 0; col < 4; col++)
            {
                int start = row * 4;
                expected[start + col] = deltaRowMajor[start] * matrix[col]
                    + deltaRowMajor[start + 1] * matrix[4 + col]
                    + deltaRowMajor[start + 2] * matrix[8 + col]
                    + deltaRowMajor[start + 3] * matrix[12 + col];
            }
            if (!AssemblyTools.IsRigid(expected))
                throw new McpException("OSD_RESULT_MATRIX");
        }
        if (expected != before.matrixRowMajor)
        {
            for (int row = 0; row < 4; row++)
            for (int col = 0; col < 4; col++)
            {
                int offset = sourceOffset + 1 + (4 * col + row) * sizeof(double);
                BinaryPrimitives.WriteDoubleLittleEndian(result.AsSpan(offset), expected[4 * row + col]);
            }
        }

        int resultOffset;
        try
        {
            after = OsdExchange.Read(result, token, out resultOffset, projections: projections);
            ValidateWirePlacement(result, resultOffset, expected, token);
        }
        catch (InvalidDataException) { throw new McpException("OSD_RESULT_MATRIX"); }

        if (resultOffset != sourceOffset || !AssemblyTools.IsRigid(after.matrixRowMajor))
            throw new McpException("OSD_RESULT_MATRIX");
        for (int i = 0; i < expected.Length; i++)
        {
            if (BitConverter.DoubleToInt64Bits(after.matrixRowMajor[i]) != BitConverter.DoubleToInt64Bits(expected[i]))
                throw new McpException("OSD_RESULT_MATRIX");
        }

        var afterSnaps = OsdSnaps.Scan(result, resultOffset, after, token);
        if (after.snapCount > 0 && afterSnaps.PlacedSha256 is null)
            throw new McpException("OSD_SNAP_OVERFLOW");
        if (beforeSnaps.Points != afterSnaps.Points || beforeSnaps.Lines != afterSnaps.Lines
            || beforeSnaps.Arcs != afterSnaps.Arcs || beforeSnaps.RawSha256 != afterSnaps.RawSha256)
            throw new McpException("OSD_RESULT_MATRIX");

        token.ThrowIfCancellationRequested();
        return result;
    }

    private static void ValidateWirePlacement(byte[] data, int matrixOffset, double[] matrix, CancellationToken token)
    {
        var wire = new OsdExchange.SurfaceBounds(matrix);
        int mode = 0;
        for (int i = MachineTools.NextRecord(data, matrixOffset); i < data.Length; i = MachineTools.NextRecord(data, i))
        {
            token.ThrowIfCancellationRequested();
            var payload = data.AsSpan(i + 1);
            switch (data[i])
            {
                case 0:
                    mode = BinaryPrimitives.ReadInt32LittleEndian(payload);
                    break;
                case 1:
                    mode = 0;
                    break;
                case 3 when mode is >= 1 and <= 3:
                    wire.Add(BinaryPrimitives.ReadSingleLittleEndian(payload),
                        BinaryPrimitives.ReadSingleLittleEndian(payload[4..]),
                        BinaryPrimitives.ReadSingleLittleEndian(payload[8..]));
                    break;
            }
        }
    }
}
