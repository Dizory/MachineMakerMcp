using System.Buffers.Binary;
using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    public sealed record GroupMember(string Path, string SourceSha256, double[]? DeltaRowMajor = null);

    [McpServerTool(Name = "group_osd", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Собрать 2–256 локальных OSD 2.00 с SHA-256 исходников. " +
        "DeltaRowMajor применяется слева к Matrix исходника. Система группы по умолчанию — Matrix первого вхождения.")]
    public static Task<string> GroupOsd(GroupMember[] members, double[]? groupMatrixRowMajor = null,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        if (members is not { Length: >= 2 and <= 256 } || members.Any(m => m is null))
            throw new McpException("OSD_GROUP_MEMBERS");
        var inputs = new byte[members.Length][];
        var summaries = new OsdExchange.Summary[members.Length];
        long size = 0;
        for (int i = 0; i < members.Length; i++)
        {
            var member = members[i];
            var source = await Snapshot(member.Path, member.SourceSha256, cancellationToken);
            size += source.Length;
            if (size > FileLimit) throw new McpException("OSD_GROUP_SIZE");
            if (member.DeltaRowMajor is { } delta)
                inputs[i] = OsdRigid.Apply(source, delta, cancellationToken, out summaries[i]);
            else
            {
                inputs[i] = source;
                summaries[i] = OsdExchange.Read(source, cancellationToken, out _);
            }
        }
        var group = OsdGrouping.Combine(inputs, groupMatrixRowMajor, cancellationToken);
        var summary = OsdExchange.Read(group.Bytes, cancellationToken, out _);
        return new
        {
            schema = "mm.osd-group/1", path = Publish("group.osd", group.Bytes, cancellationToken),
            summary, group.MaxFloat32Error,
            sources = members.Select((m, i) => new
            {
                m.Path, m.SourceSha256, summaries[i].metadataOnly, summaries[i].snapCount,
                effectiveSha256 = summaries[i].sha256, summaries[i].payloadSha256,
                matrixToGroupRowMajor = group.RelativeMatrices[i]
            }).ToArray()
        };
    });
}

internal static class OsdGrouping
{
    internal sealed record Result(byte[] Bytes, double[][] RelativeMatrices, double MaxFloat32Error);
    private const int HeaderSize = 105, MatrixSize = 129;

    internal static Result Combine(byte[][] members, double[]? frame, CancellationToken token)
    {
        var summaries = new OsdExchange.Summary[members.Length];
        var offsets = new int[members.Length];
        long length = HeaderSize + MatrixSize;
        for (int i = 0; i < members.Length; i++)
        {
            summaries[i] = OsdExchange.Read(members[i], token, out offsets[i]);
            length += members[i].Length - offsets[i] - MatrixSize;
        }
        if (length > MillingInventory.ImageLimit) throw new McpException("OSD_GROUP_SIZE");
        frame ??= summaries[0].matrixRowMajor;
        if (!AssemblyTools.IsRigid(frame)) throw new McpException("OSD_GROUP_MATRIX");

        using var output = new MemoryStream((int)length);
        output.Write(members[0], 0, HeaderSize);
        output.WriteByte(7);
        Span<byte> matrixValue = stackalloc byte[sizeof(double)];
        for (int col = 0; col < 4; col++)
        for (int row = 0; row < 4; row++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(matrixValue, frame[4 * row + col]);
            output.Write(matrixValue);
        }

        double error = 0;
        var matrices = new double[members.Length][];
        for (int i = 0; i < members.Length; i++)
        {
            matrices[i] = Relative(frame, summaries[i].matrixRowMajor);
            if (summaries[i].metadataOnly) continue;
            CopyBody(output, members[i].AsSpan(offsets[i] + MatrixSize), matrices[i], ref error, token);
        }
        var bytes = MergePasses(output.GetBuffer().AsSpan(0, (int)output.Length), HeaderSize + MatrixSize, token);
        var summary = OsdExchange.Read(bytes, token, out int offset);
        var snaps = OsdSnaps.Scan(bytes, offset, summary, token);
        if (summary.surfaceVertices != summaries.Sum(s => s.surfaceVertices) ||
            summary.snapCount != summaries.Sum(s => s.snapCount) ||
            (summary.snapCount > 0 && snaps.PlacedSha256 is null))
            throw new McpException("OSD_GROUP_RESULT");
        return new(bytes, matrices, error);
    }

    // SprutCAM 19 rejects concatenated Shade/Wire pairs even for individually valid members.
    // Preserve primitive order per pass and the original global Snap order (indices are public).
    internal static byte[] MergePasses(ReadOnlySpan<byte> data, int start, CancellationToken token,
        string limitError = "OSD_GROUP_SIZE")
    {
        if (start == data.Length) return data.ToArray();
        using var output = new MemoryStream(data.Length);
        output.Write(data[..start]);
        const int snaps = -1;
        ReadOnlySpan<int> passes = [1, 0, snaps];
        foreach (int pass in passes)
        {
            if (pass != snaps)
            {
                if (output.Length > MillingInventory.ImageLimit - 2) throw new McpException(limitError);
                output.WriteByte(5);
                output.WriteByte((byte)pass);
            }
            int color = -1, writtenColor = -1;
            bool copying = false;
            for (int i = start, end; i < data.Length; i = end)
            {
                token.ThrowIfCancellationRequested();
                end = MachineTools.NextRecord(data, i);
                int op = data[i];
                if (op is 8 or 9 or 10)
                {
                    if (pass == snaps) output.Write(data[i..end]);
                }
                else if (pass == snaps || op == 5) continue;
                else
                {
                    if (op == 0)
                    {
                        int mode = BinaryPrimitives.ReadInt32LittleEndian(data[(i + 1)..]);
                        copying = pass == (mode >= 4 ? 1 : 0);
                        // Wire blocks can inherit RGB from the surface of their own member.
                        if (copying && color != writtenColor)
                        {
                            output.Write(data.Slice(color, 13));
                            writtenColor = color;
                        }
                    }
                    if (op == 4)
                    {
                        color = i;
                        if (copying) writtenColor = color;
                    }
                    if (copying) output.Write(data[i..end]);
                    if (op == 1) copying = false;
                }
                if (output.Length > MillingInventory.ImageLimit) throw new McpException(limitError);
            }
        }
        return output.ToArray();
    }

    private static double[] Relative(double[] frame, double[] pose)
    {
        if (!AssemblyTools.IsRigid(pose)) throw new McpException("OSD_GROUP_MATRIX");
        if (frame.AsSpan().SequenceEqual(pose))
            return [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

        // R_frame^T * R_pose and R_frame^T * (t_pose - t_frame).
        double x = pose[3] - frame[3], y = pose[7] - frame[7], z = pose[11] - frame[11];
        var relative = new double[16];
        relative[15] = 1;
        for (int row = 0; row < 3; row++)
        {
            for (int col = 0; col < 3; col++)
                relative[4 * row + col] = frame[row] * pose[col] +
                    frame[4 + row] * pose[4 + col] + frame[8 + row] * pose[8 + col];
            relative[4 * row + 3] = frame[row] * x + frame[4 + row] * y + frame[8 + row] * z;
        }
        if (!AssemblyTools.IsRigid(relative)) throw new McpException("OSD_GROUP_MATRIX");
        return relative;
    }

    private static void CopyBody(MemoryStream output, ReadOnlySpan<byte> body, double[] pose,
        ref double error, CancellationToken token)
    {
        Span<byte> record = stackalloc byte[105];
        Span<double> snap = stackalloc double[13];
        Span<byte> color = stackalloc byte[13];
        bool colored = false;
        for (int start = 0; start < body.Length;)
        {
            token.ThrowIfCancellationRequested();
            int end = MachineTools.NextRecord(body, start);
            var current = record[..(end - start)];
            body[start..end].CopyTo(current);
            var payload = current[1..];
            switch (current[0])
            {
                case 2:
                    TransformSingle(payload, pose, translate: false, ref error);
                    break;
                case 3:
                    if (!colored)
                    {
                        // Each input starts with the standalone reader's default color.
                        color[0] = 4;
                        for (int i = 1; i < color.Length; i += sizeof(float))
                            BinaryPrimitives.WriteSingleLittleEndian(color[i..], 0.6f);
                        output.Write(color);
                        colored = true;
                    }
                    TransformSingle(payload, pose, translate: true, ref error);
                    break;
                case 4:
                    colored = true;
                    break;
                case 8 or 9 or 10:
                    OsdSnapRecord.Project(current[0], payload, pose, snap);
                    for (int i = 0; i < payload.Length / sizeof(double); i++)
                        BinaryPrimitives.WriteDoubleLittleEndian(payload[(i * sizeof(double))..], snap[i]);
                    break;
            }
            output.Write(current);
            if (output.Length > MillingInventory.ImageLimit) throw new McpException("OSD_GROUP_SIZE");
            start = end;
        }
    }

    private static void TransformSingle(Span<byte> payload, double[] pose, bool translate, ref double error)
    {
        double x = BinaryPrimitives.ReadSingleLittleEndian(payload);
        double y = BinaryPrimitives.ReadSingleLittleEndian(payload[4..]);
        double z = BinaryPrimitives.ReadSingleLittleEndian(payload[8..]);
        for (int row = 0; row < 3; row++)
        {
            int k = 4 * row;
            double value = pose[k] * x + pose[k + 1] * y + pose[k + 2] * z;
            if (translate) value += pose[k + 3];
            float stored = (float)value;
            if (!float.IsFinite(stored)) throw new McpException("OSD_GROUP_PRECISION");
            if (translate) error = Math.Max(error, Math.Abs(value - stored));
            BinaryPrimitives.WriteSingleLittleEndian(payload[(row * sizeof(float))..], stored);
        }
    }
}
