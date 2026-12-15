using System.Buffers.Binary;
using System.ComponentModel;
using System.Security.Cryptography;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "inspect_osd_snaps", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Читать привязки OSD 2.00 по порядку, без удаления повторов. Коды 8, 9, 10. " +
        "geometry.normal хранит знак файла, readerNormal — обратный знак MachineCore. " +
        "При placed=true жёсткая Matrix применяется к точкам, к нормалям только поворот. " +
        "Для следующей страницы передайте sourceSha256 и firstSnap=nextSnap. До 512 записей.")]
    public static Task<string> InspectSnaps(string path, string? sourceSha256 = null, bool placed = false,
        int firstSnap = 0, int snapCount = 64, CancellationToken cancellationToken = default) =>
        Run(cancellationToken, async () =>
        {
            var bytes = await Snapshot(path, sourceSha256, cancellationToken, optional: true);
            var info = OsdExchange.Read(bytes, cancellationToken, out int offset);
            if (firstSnap < 0 || firstSnap > info.snapCount || snapCount is < 1 or > 512)
                throw new McpException("OSD_PAGE_RANGE");
            int end = Math.Min(firstSnap + snapCount, info.snapCount);
            var records = new List<object>(end - firstSnap);
            var summary = OsdSnaps.Scan(bytes, offset, info, cancellationToken, records, firstSnap, end, placed);
            if (placed && !summary.Rigid) throw new McpException("OSD_SNAP_MATRIX");
            if (placed && summary.PlacedSha256 == null && info.snapCount > 0)
                throw new McpException("OSD_SNAP_OVERFLOW");
            return new
            {
                schema = "mm.osd-snaps/1", sourceSha256 = info.sha256, info.matrixRowMajor, info.snapCount,
                frame = placed ? "osd-placed" : "osd-local", units = "unknown", summary,
                firstSnap, records, nextSnap = end < info.snapCount ? (int?)end : null
            };
        });
}

internal static class OsdSnaps
{
    internal sealed record Summary(int Points, int Lines, int Arcs, bool Rigid, string? RawSha256, string? PlacedSha256);

    internal sealed record Snap(int index, int offset, int opcode, string kind, object geometry, double[] readerNormal);

    internal sealed record Preview(int SnapCount, Snap[] SnapPreview)
    {
        public bool HasMoreSnaps => SnapPreview.Length < SnapCount;
    }

    internal static Preview PlacePreview(List<Sample> samples, int count, double[] matrix) =>
        new(count, samples.Select(sample => sample.Place(matrix)).ToArray());

    internal const int DefaultPreviewLimit = 8;

    internal static void Capture(List<Sample>? samples, int index, int offset, byte opcode, ReadOnlySpan<byte> payload,
        int limit = DefaultPreviewLimit, Dictionary<int, Sample?>? extraPoints = null)
    {
        bool preview = samples != null && index < limit;
        bool requested = opcode == 8 && extraPoints?.ContainsKey(index) == true;
        if (!preview && !requested) return;

        var sample = new Sample(index, offset, opcode, payload.ToArray());
        if (preview) samples!.Add(sample);
        if (requested) extraPoints![index] = sample;
    }

    internal sealed record Sample(int Index, int Offset, byte Opcode, byte[] Payload)
    {
        internal Snap Place(double[] matrix)
        {
            Span<double> values = stackalloc double[13];
            try { OsdSnapRecord.Project(Opcode, Payload, matrix, values); }
            catch (InvalidDataException) { throw new McpException("OSD_SNAP_OVERFLOW"); }
            return Describe(Index, Offset, Opcode, values);
        }
    }

    private static Snap Describe(int index, int offset, byte opcode, ReadOnlySpan<double> fields)
    {
        int n = OsdSnapRecord.NormalOffset(opcode);
        return new(index, offset, opcode, opcode == 8 ? "point" : opcode == 9 ? "line" : "arc",
            OsdSnapRecord.Describe(opcode, fields), [-fields[n], -fields[n + 1], -fields[n + 2]]);
    }

    // Hash only Snap records, not offsets or interspersed drawing commands. Keep order and duplicates.
    internal static Summary Scan(byte[] data, int matrixOffset, OsdExchange.Summary info, CancellationToken token,
        List<object>? page = null, int first = 0, int end = 0, bool placed = false, List<Sample>? samples = null,
        Dictionary<int, Sample?>? extraPoints = null)
    {
        token.ThrowIfCancellationRequested();
        bool rigid = AssemblyTools.IsRigid(info.matrixRowMajor);
        if (info.snapCount == 0) return new(0, 0, 0, rigid, null, null);
        bool project = rigid;
        int index = 0, points = 0, lines = 0, arcs = 0;
        using var rawHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var placedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<double> values = stackalloc double[13];
        Span<byte> encoded = stackalloc byte[1 + 13 * sizeof(double)];
        for (int offset = MachineTools.NextRecord(data, matrixOffset); offset < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int next = MachineTools.NextRecord(data, offset);
            byte opcode = data[offset];
            if (opcode is 8 or 9 or 10)
            {
                if (opcode == 8) points++;
                else if (opcode == 9) lines++;
                else arcs++;
                var record = data.AsSpan(offset, next - offset);
                rawHash.AppendData(record);
                Capture(samples, index, offset, opcode, record[1..], extraPoints: extraPoints);
                int length = (record.Length - 1) / sizeof(double);
                var fields = values[..length];
                if (project)
                {
                    // Read() has already validated record boundaries and every input double.
                    // Overflow of a placed coordinate must not prevent inspection of the local stream.
                    try { OsdSnapRecord.Project(opcode, record[1..], info.matrixRowMajor, fields); }
                    catch (InvalidDataException) { project = false; }
                    if (project)
                    {
                        encoded[0] = opcode;
                        for (int i = 0; i < length; i++)
                            BinaryPrimitives.WriteDoubleLittleEndian(encoded[(1 + i * sizeof(double))..],
                                fields[i] == 0d ? 0d : fields[i]);
                        placedHash.AppendData(encoded[..record.Length]);
                    }
                }
                if (page != null && index >= first && index < end && (!placed || project))
                {
                    if (!placed) OsdSnapRecord.Project(opcode, record[1..], null, fields);
                    page.Add(Describe(index, offset, opcode, fields));
                }
                index++;
            }
            offset = next;
        }
        if (index != info.snapCount) throw new InvalidDataException("Inconsistent Snap count.");
        return new(points, lines, arcs, rigid, Convert.ToHexStringLower(rawHash.GetHashAndReset()),
            project ? Convert.ToHexStringLower(placedHash.GetHashAndReset()) : null);
    }

    internal static bool? SamePlaced(Summary a, Summary b)
    {
        if (a.Points != b.Points || a.Lines != b.Lines || a.Arcs != b.Arcs) return false;
        if (a.RawSha256 == null || a.PlacedSha256 == null || b.PlacedSha256 == null) return null;
        return a.PlacedSha256 == b.PlacedSha256;
    }
}
