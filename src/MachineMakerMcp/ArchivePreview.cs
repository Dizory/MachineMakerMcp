using System.Buffers.Binary;
using System.IO.Compression;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed partial class AssemblyArchive
{
    private const string PreviewEntry = "mechanism_preview.png";
    internal static XElement? Child(XElement? element, string name) =>
        element?.Elements().FirstOrDefault(e => e.Name.LocalName == name);
    private static string TypeName(XElement element) =>
        ((string?)element.Attribute(Instance + "type") ?? element.Name.LocalName).Split(':')[^1];
}

// Orthographic preview in design coordinates. Resolve DataContract references as data only.
internal static class ArchivePreview
{
    private static readonly XNamespace Ref = "http://schemas.microsoft.com/2003/10/Serialization/";
    private static XElement? Child(XElement? e, string key) => AssemblyArchive.Child(e, key);
    private static double[] Identity() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
    private const int Size = 384;
    private readonly record struct Point(double X, double Y, double Depth);

    internal static byte[] Render(XElement root, Dictionary<string, byte[]> files, CancellationToken token,
        out int boundsOnly)
    {
        boundsOnly = 0;
        var ids = root.DescendantsAndSelf().Where(e => e.Attribute(Ref + "Id") != null)
            .ToDictionary(e => e.Attribute(Ref + "Id")!.Value);
        XElement? Resolve(XElement? e) => e?.Attribute(Ref + "Ref") is { } r ? ids.GetValueOrDefault(r.Value) : e;
        var matrices = new Dictionary<XElement, double[]>();
        var parents = new Dictionary<XElement, (XElement Node, XElement Place)>();
        foreach (var link in root.Descendants().Where(e => Child(e, "Parent") != null && Child(e, "Child") != null))
        {
            var from = Resolve(Child(link, "Parent"));
            var to = Resolve(Child(link, "Child"));
            if (from != null && Resolve(Child(from, "Owner")) is { } p && Resolve(Child(to, "Owner")) is { } c)
                parents[c] = (p, from);
        }
        double[] Local(XElement e)
        {
            var location = Resolve(Child(e, "Location"));
            var mat = Child(location, "Matrix");
            var value = Identity();
            for (int i = 0; i < 16; i++)
                if (Child(mat, $"m{i / 4}{i % 4}") is { } cell) value[i] = (double)cell;
            for (int i = 0; i < 3; i++)
                if (Child(Child(location, "Position"), "xyz"[i].ToString()) is { } pos) value[i * 4 + 3] = (double)pos;
            return value;
        }
        double[] World(XElement e, int depth = 0)
        {
            if (depth > 128) throw new McpException("MMA_PARENT_CYCLE");
            if (matrices.TryGetValue(e, out var done)) return done;
            var frame = Local(e);
            if (parents.TryGetValue(e, out var parent))
                frame = KinematicPoses.Multiply(World(parent.Node, depth + 1), KinematicPoses.Multiply(Local(parent.Place), frame));
            return matrices[e] = frame;
        }
        var images = files.Where(p => p.Key.EndsWith(".osd", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(p => p.Key.Replace('\\', '/'), p => p.Value, StringComparer.OrdinalIgnoreCase);
        var placed = new List<(Point[] Vertices, int[][] Faces)>();
        var pivots = new List<Point>();
        var joints = new List<(Point A, Point B)>();
        int budget = 500000;
        static Point Project(double[] m, double x = 0, double y = 0, double z = 0)
        {
            double Row(int i) => m[i] * x + m[i + 1] * y + m[i + 2] * z + m[i + 3];
            double a = Row(0), b = Row(4), c = Row(8);
            if (!double.IsFinite(a + b + c) || Math.Max(Math.Max(Math.Abs(a), Math.Abs(b)), Math.Abs(c)) > 1e90)
                throw new McpException("MMA_PREVIEW_RANGE");
            return new((a - b) * .70710678, (a + b - 2 * c) * .40824829, (a + b + c) * .57735027);
        }
        foreach (var node in root.DescendantsAndSelf().Where(n => Child(n, "VisualModel") != null))
        {
            token.ThrowIfCancellationRequested();
            var world = World(node);
            var point = Project(world);
            pivots.Add(point);
            if (parents.TryGetValue(node, out var parent)) joints.Add((Project(World(parent.Node)), point));
            var model = Resolve(Child(node, "VisualModel"));
            if (Child(model, "m_Visibility")?.Value == "false" || Child(model, "FileName")?.Value is not { Length: > 0 } name) continue;
            if (!images.TryGetValue(name.Replace('\\', '/'), out var bytes)) throw new McpException("MMA_PREVIEW_ASSET");
            var info = OsdExchange.Read(bytes, token, out _);
            if (info.metadataOnly) continue;
            OsdMesh mesh;
            if (info.surfaceVertices > Math.Min(budget, OsdMesh.Limit))
            {
                if (info.min == null || info.max == null) continue;
                // A large visual must not prevent export of its original OSD.
                var corners = Enumerable.Range(0, 8).Select(i => Enumerable.Range(0, 3)
                    .Select(k => (i & (1 << k)) == 0 ? info.min[k] : info.max[k]).ToArray()).ToArray();
                mesh = new OsdMesh(corners, [[0,1,2],[1,3,2],[4,5,6],[5,7,6],[0,2,4],[2,6,4],
                    [1,3,5],[3,7,5],[0,1,4],[1,5,4],[2,3,6],[3,7,6]]);
                boundsOnly++;
            }
            else
            {
                budget -= info.surfaceVertices;
                mesh = OsdMesh.Decode(bytes, true, token);
            }
            placed.Add((mesh.Vertices.Select(p => Project(world, p[0], p[1], p[2])).ToArray(), mesh.Triangles));
        }
        var all = placed.Count > 0 ? placed.SelectMany(m => m.Vertices).ToArray() : pivots.ToArray();
        if (all.Length == 0) throw new McpException("MMA_PREVIEW_EMPTY");
        var minX = all.Min(p => p.X); var maxX = all.Max(p => p.X);
        var minY = all.Min(p => p.Y); var maxY = all.Max(p => p.Y);
        var scale = (Size - 40) / Math.Max(1e-10, Math.Max(maxX - minX, maxY - minY));
        Point Screen(Point p) => new(Size * .5 + (p.X - (minX + maxX) * .5) * scale,
            Size * .5 + (p.Y - (minY + maxY) * .5) * scale, p.Depth);
        var depth = Enumerable.Repeat(double.NegativeInfinity, Size * Size).ToArray();
        var rgb = Enumerable.Repeat((byte)248, Size * (Size * 3 + 1)).ToArray();
        for (int i = 0; i < Size; i++) rgb[i * (Size * 3 + 1)] = 0;
        void Pixel(int x, int y, double d, byte tone)
        {
            if ((uint)x >= Size || (uint)y >= Size || d < depth[y * Size + x]) return;
            depth[y * Size + x] = d;
            int k = y * (Size * 3 + 1) + x * 3 + 1;
            rgb[k] = tone; rgb[k + 1] = (byte)(tone + 27); rgb[k + 2] = (byte)(tone + 48);
        }
        long raster = 0;
        foreach (var (vertices, faces) in placed)
        {
            var projected = vertices.Select(Screen).ToArray();
            foreach (var face in faces)
            {
                token.ThrowIfCancellationRequested();
                Point a = projected[face[0]], b = projected[face[1]], c = projected[face[2]];
                double ux = b.X - a.X, uy = b.Y - a.Y, vx = c.X - a.X, vy = c.Y - a.Y, det = ux * vy - uy * vx;
                if (Math.Abs(det) < 1e-9) continue;
                int x0 = (int)Math.Min(a.X, Math.Min(b.X, c.X)), x1 = (int)Math.Max(a.X, Math.Max(b.X, c.X));
                int y0 = (int)Math.Min(a.Y, Math.Min(b.Y, c.Y)), y1 = (int)Math.Max(a.Y, Math.Max(b.Y, c.Y));
                if ((raster += (x1 - x0 + 1) * (y1 - y0 + 1)) > 150000000) throw new McpException("MMA_PREVIEW_COMPLEXITY");
                double uz = (b.Depth - a.Depth) * scale, vz = (c.Depth - a.Depth) * scale;
                var tone = (byte)(68 + 121 / (1 + Math.Abs((uy * vz - uz * vy) / det) * .54 + Math.Abs((uz * vx - ux * vz) / det) * .91));
                for (int y = y0; y <= y1; y++) for (int x = x0; x <= x1; x++)
                {
                    double u = ((x + .5 - a.X) * vy - (y + .5 - a.Y) * vx) / det;
                    double v = ((y + .5 - a.Y) * ux - (x + .5 - a.X) * uy) / det;
                    if (u >= 0 && v >= 0 && u + v <= 1) Pixel(x, y, a.Depth + u * (b.Depth - a.Depth) + v * (c.Depth - a.Depth), tone);
                }
            }
        }
        if (placed.Count == 0)
        {
            foreach (var joint in joints)
            {
                var a = Screen(joint.A); var b = Screen(joint.B);
                for (int i = 0; i <= Size; i++) Pixel((int)(a.X + (b.X - a.X) * i / Size), (int)(a.Y + (b.Y - a.Y) * i / Size), 1, 81);
            }
            foreach (var p in pivots.Select(Screen))
                for (int y = -4; y <= 4; y++) for (int x = -4; x <= 4; x++) if (x * x + y * y <= 16) Pixel((int)p.X + x, (int)p.Y + y, 2, 23);
        }
        return Png(rgb);
    }

    private static byte[] Png(byte[] scanlines)
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        void Chunk(ReadOnlySpan<byte> tag, ReadOnlySpan<byte> bytes)
        {
            Span<byte> word = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(word, bytes.Length);
            output.Write(word); output.Write(tag); output.Write(bytes);
            uint crc = 0xffffffff;
            void Update(byte b)
            {
                crc ^= b;
                for (int k = 0; k < 8; k++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0);
            }
            foreach (var b in tag) Update(b);
            foreach (var b in bytes) Update(b);
            BinaryPrimitives.WriteUInt32BigEndian(word, ~crc); output.Write(word);
        }
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, Size);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], Size);
        header[8] = 8; header[9] = 2;
        Chunk("IHDR"u8, header);
        using var encoded = new MemoryStream();
        using (var compressor = new ZLibStream(encoded, CompressionLevel.Fastest, true)) compressor.Write(scanlines);
        Chunk("IDAT"u8, encoded.ToArray()); Chunk("IEND"u8, []);
        return output.ToArray();
    }
}
