using System.Buffers.Binary;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class SwissGroupedImage
{
    private const int HeaderSize = 105;
    private const int BoxPayload = HeaderSize + 1;

    internal static byte[] Combine(byte[] first, byte[] second)
    {
        if (first is null || second is null || first.Length != second.Length)
            throw ProfileError();

        var a = ReadLayout(first);
        var b = ReadLayout(second);
        if (!first.AsSpan(a.Matrix, 128).SequenceEqual(second.AsSpan(b.Matrix, 128)))
            throw ProfileError();

        int length = first.Length + (b.LineMode - b.Surface) + (second.Length - b.Lines);
        byte[] combined = new byte[length];
        var output = combined.AsSpan();
        first.AsSpan(0, a.LineMode).CopyTo(output);
        output = output[a.LineMode..];
        second.AsSpan(b.Surface, b.LineMode - b.Surface).CopyTo(output);
        output = output[(b.LineMode - b.Surface)..];
        first.AsSpan(a.LineMode).CopyTo(output);
        second.AsSpan(b.Lines).CopyTo(output[(first.Length - a.LineMode)..]);

        for (int i = 0; i < 6; i++)
        {
            int offset = BoxPayload + i * sizeof(double);
            double left = BinaryPrimitives.ReadDoubleLittleEndian(first.AsSpan(offset));
            double right = BinaryPrimitives.ReadDoubleLittleEndian(second.AsSpan(offset));
            BinaryPrimitives.WriteDoubleLittleEndian(combined.AsSpan(offset),
                i < 3 ? Math.Min(left, right) : Math.Max(left, right));
        }

        return combined;
    }

    private static (int Matrix, int Surface, int LineMode, int Lines) ReadLayout(ReadOnlySpan<byte> data)
    {
        if (data.Length is not (536 or 3587) ||
            data[..100].IndexOf("OpenGL stream file (version 2.00)"u8) < 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(data[101..]) != 2 || data[HeaderSize] != 6)
            throw ProfileError();

        for (int i = 0; i < 3; i++)
        {
            int offset = BoxPayload + i * sizeof(double);
            double min = BinaryPrimitives.ReadDoubleLittleEndian(data[offset..]);
            double max = BinaryPrimitives.ReadDoubleLittleEndian(data[(offset + 3 * sizeof(double))..]);
            if (!double.IsFinite(min) || !double.IsFinite(max) || min > max)
                throw ProfileError();
        }

        bool v19 = data.Length == 536;
        int blocks = v19 ? 1 : 4;
        int matrix = Next(data, HeaderSize);
        if (data[matrix] != 7)
            throw ProfileError();
        int shadeMode = Next(data, matrix);
        if (data[shadeMode] != 5 || data[shadeMode + 1] != 1)
            throw ProfileError();

        int surface = Next(data, shadeMode);
        int lineMode = EndOfSection(data, surface, v19 ? 4 : 6, v19 ? 12 : 6, blocks);
        if (lineMode == data.Length || data[lineMode + 1] != 0)
            throw ProfileError();
        int lines = Next(data, lineMode);
        if (EndOfSection(data, lines, v19 ? 2 : 3, v19 ? 0 : 7, blocks) != data.Length)
            throw ProfileError();

        return (matrix + 1, surface, lineMode, lines);
    }

    private static int EndOfSection(ReadOnlySpan<byte> data, int offset, int mode, int vertexCount, int blockCount)
    {
        bool inside = false;
        int vertices = 0, blocks = 0;
        while (offset < data.Length)
        {
            int end = Next(data, offset);
            switch (data[offset])
            {
                case 0 when !inside && BinaryPrimitives.ReadInt32LittleEndian(data[(offset + 1)..]) == mode:
                    vertices = 0;
                    inside = true;
                    break;
                case 1 when inside && vertices == vertexCount:
                    blocks++;
                    inside = false;
                    break;
                case 3 when inside:
                    vertices++;
                    break;
                case 2 or 4 or 8 or 9:
                    break;
                case 5 when !inside && blocks == blockCount:
                    return offset;
                default:
                    throw ProfileError();
            }
            offset = end;
        }

        if (inside || blocks != blockCount)
            throw ProfileError();
        return offset;
    }

    private static int Next(ReadOnlySpan<byte> data, int offset)
    {
        try
        {
            return MachineTools.NextRecord(data, offset);
        }
        catch (InvalidDataException)
        {
            throw ProfileError();
        }
    }

    private static McpException ProfileError() => new("SWISS_DRAFT_PROFILE");
}
