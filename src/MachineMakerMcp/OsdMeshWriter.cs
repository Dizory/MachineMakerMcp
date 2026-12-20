using System.Numerics;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class OsdMeshWriter
{
    private const byte Begin = 0, End = 1, Normal = 2, Vertex = 3, Color = 4, ShadeWireMode = 5, Box = 6, Matrix = 7;
    private const int Lines = 1, Triangles = 4;
    private const double FloatTolerance = 0.001;
    private const double SharpAngle = Math.PI / 6;

    private readonly record struct Point(double X, double Y, double Z)
    {
        internal double Dot(Point other) => X * other.X + Y * other.Y + Z * other.Z;
    }

    private readonly record struct Edge(Point FirstNormal, bool FirstForward, int Count,
        double MinAngle, double MaxAngle, bool Sharp);

    internal static byte[] Encode(OsdMesh mesh, double[] matrixRowMajor, string signature, double[] color,
        CancellationToken token, double[][]? triangleColors = null, bool writeWire = true)
    {
        token.ThrowIfCancellationRequested();
        ReadOnlySpan<byte> title = signature switch
        {
            "The CAM" => "+ The CAM: OpenGL stream file (version 2.00)"u8,
            "SprutCAM" => "+SprutCAM: OpenGL stream file (version 2.00)"u8,
            _ => throw new McpException("OSD_SIGNATURE: Expected The CAM or SprutCAM.")
        };
        if (matrixRowMajor is not { Length: 16 } || matrixRowMajor.Any(value => !double.IsFinite(value)) ||
            matrixRowMajor[12] != 0 || matrixRowMajor[13] != 0 || matrixRowMajor[14] != 0 ||
            matrixRowMajor[15] != 1)
            throw new McpException("OSD_MATRIX: Expected a finite affine 4×4 matrix in row-major order.");
        if (color is not { Length: 3 } || color.Any(value => !double.IsFinite(value) || value is < 0 or > 1))
            throw new McpException("OSD_COLOR: Expected three finite RGB components between 0 and 1.");
        if (mesh?.Vertices is not { Length: > 0 } vertices || mesh.Triangles is not { Length: > 0 } triangles)
            throw new McpException("OSD_MESH_EMPTY: Expected vertices and triangles.");
        if (vertices.Length > 3 * OsdMesh.Limit || triangles.Length > OsdMesh.Limit)
            throw new McpException("OSD_MESH_LIMIT: Expected at most 300000 vertices and 100000 triangles.");

        if (triangleColors != null && (triangleColors.Length != triangles.Length ||
            triangleColors.Any(rgb => rgb is not { Length: 3 } ||
                rgb.Any(value => !double.IsFinite(value) || value is < 0 or > 1))))
            throw new McpException("OSD_TRIANGLE_COLORS: Expected one RGB triple per triangle.");

        var points = new Vector3[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (vertices[i] is not { Length: 3 } vertex || vertex.Any(value => !double.IsFinite(value)))
                throw new McpException("OSD_VERTEX: Each vertex must contain three finite coordinates.");
            points[i] = new Vector3(ToFloat(vertex[0]), ToFloat(vertex[1]), ToFloat(vertex[2]));
        }

        Vector3 min = new(float.PositiveInfinity);
        Vector3 max = new(float.NegativeInfinity);
        var used = new bool[vertices.Length];
        var normals = new Point[triangles.Length];
        var edges = new Dictionary<(int A, int B), Edge>();
        for (int i = 0; i < triangles.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (triangles[i] is not { Length: 3 } triangle || triangle.Any(index => (uint)index >= (uint)points.Length))
                throw new McpException("OSD_TRIANGLE_INDEX: Each triangle must contain three valid vertex indices.");
            int a = triangle[0], b = triangle[1], c = triangle[2];
            if (a == b || b == c || c == a)
                throw new McpException("OSD_TRIANGLE_DEGENERATE: A triangle repeats a vertex index.");
            foreach (int index in triangle)
            {
                if (used[index]) continue;
                used[index] = true;
                CheckPlacement(matrixRowMajor, points[index]);
                min = Vector3.Min(min, points[index]);
                max = Vector3.Max(max, points[index]);
            }

            Point source = Cross(ReadPoint(vertices[a]), ReadPoint(vertices[b]), ReadPoint(vertices[c]));
            if (source.Dot(source) == 0)
                throw new McpException("OSD_TRIANGLE_DEGENERATE: A triangle has zero area.");
            Point normal = Cross(ReadPoint(points[a]), ReadPoint(points[b]), ReadPoint(points[c]));
            double length = Math.Sqrt(normal.Dot(normal));
            if (length == 0 || source.Dot(normal) <= 0)
                throw new McpException("OSD_MESH_PRECISION: Float32 collapses or reverses a triangle.");
            normals[i] = new Point(normal.X / length, normal.Y / length, normal.Z / length);
            if (!writeWire) continue;
            double sourceLength = Math.Sqrt(source.Dot(source));
            var faceNormal = new Point(source.X / sourceLength, source.Y / sourceLength, source.Z / sourceLength);
            AddEdge(a, b, faceNormal);
            AddEdge(b, c, faceNormal);
            AddEdge(c, a, faceNormal);
        }

        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(title);
        writer.Write(new byte[101 - title.Length]);
        writer.Write(2);
        writer.Write(Box);
        writer.Write((double)min.X);
        writer.Write((double)min.Y);
        writer.Write((double)min.Z);
        writer.Write((double)max.X);
        writer.Write((double)max.Y);
        writer.Write((double)max.Z);
        writer.Write(new byte[16]);
        writer.Write(Matrix);
        for (int column = 0; column < 4; column++)
            for (int row = 0; row < 4; row++)
                writer.Write(matrixRowMajor[4 * row + column]);

        writer.Write(ShadeWireMode);
        writer.Write((byte)1);
        double[]? currentColor = null;
        for (int i = 0; i < triangles.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            double[] nextColor = triangleColors?[i] ?? color;
            if (currentColor == null || !currentColor.AsSpan().SequenceEqual(nextColor))
            {
                if (currentColor != null) writer.Write(End);
                writer.Write(Color);
                foreach (double component in nextColor) writer.Write((float)component);
                writer.Write(Begin);
                writer.Write(Triangles);
                currentColor = nextColor;
            }
            Point normal = normals[i];
            WriteVector(writer, Normal, new Vector3((float)normal.X, (float)normal.Y, (float)normal.Z));
            foreach (int index in triangles[i]) WriteVector(writer, Vertex, points[index]);
        }
        writer.Write(End);
        writer.Write(ShadeWireMode);
        writer.Write((byte)0);

        bool hasLines = false;
        foreach (var (indices, edge) in edges)
        {
            token.ThrowIfCancellationRequested();
            if (edge.Count > 1 && !edge.Sharp) continue;
            if (!hasLines)
            {
                writer.Write(Begin);
                writer.Write(Lines);
                hasLines = true;
            }
            WriteVector(writer, Vertex, points[indices.A]);
            WriteVector(writer, Vertex, points[indices.B]);
        }
        if (hasLines) writer.Write(End);

        token.ThrowIfCancellationRequested();
        return buffer.ToArray();

        void AddEdge(int first, int second, Point normal)
        {
            var key = (Math.Min(first, second), Math.Max(first, second));
            if (!edges.TryGetValue(key, out Edge edge))
            {
                edges.Add(key, new Edge(normal, first < second, 1, 0, 0, false));
                return;
            }

            if (edge.Sharp) return;

            // Adjacent oriented faces traverse their shared edge in opposite directions.
            if (edge.FirstForward == (first < second))
                normal = new Point(-normal.X, -normal.Y, -normal.Z);
            Point a = ReadPoint(vertices[key.Item1]);
            Point b = ReadPoint(vertices[key.Item2]);
            var direction = new Point(b.X - a.X, b.Y - a.Y, b.Z - a.Z);
            var zero = new Point();
            double sine = Cross(zero, edge.FirstNormal, normal).Dot(direction) /
                Math.Sqrt(direction.Dot(direction));
            double angle = Math.Atan2(sine, edge.FirstNormal.Dot(normal));

            // While the edge is smooth all angles are within 30 degrees of the first face.
            double minAngle = Math.Min(edge.MinAngle, angle);
            double maxAngle = Math.Max(edge.MaxAngle, angle);
            edges[key] = edge with
            {
                Count = edge.Count + 1,
                MinAngle = minAngle,
                MaxAngle = maxAngle,
                Sharp = maxAngle - minAngle >= SharpAngle - 1e-14
            };
        }
    }

    private static Point ReadPoint(double[] vertex) => new(vertex[0], vertex[1], vertex[2]);

    private static Point ReadPoint(Vector3 vertex) => new(vertex.X, vertex.Y, vertex.Z);

    private static Point Cross(Point a, Point b, Point c)
    {
        var ab = new Point(b.X - a.X, b.Y - a.Y, b.Z - a.Z);
        var ac = new Point(c.X - a.X, c.Y - a.Y, c.Z - a.Z);
        return new Point(ab.Y * ac.Z - ab.Z * ac.Y, ab.Z * ac.X - ab.X * ac.Z, ab.X * ac.Y - ab.Y * ac.X);
    }

    private static float ToFloat(double value)
    {
        float stored = (float)value;
        if (!float.IsFinite(stored) || Math.Abs(stored - value) > FloatTolerance)
            throw new McpException("OSD_MESH_PRECISION: A vertex coordinate loses more than 0.001 in Float32.");
        return stored;
    }

    private static void CheckPlacement(double[] matrix, Vector3 point)
    {
        for (int row = 0; row < 12; row += 4)
        {
            double value = matrix[row] * point.X + matrix[row + 1] * point.Y +
                matrix[row + 2] * point.Z + matrix[row + 3];
            if (!double.IsFinite(value))
                throw new McpException("OSD_MATRIX: The placement produces a nonfinite surface position.");
        }
    }

    private static void WriteVector(BinaryWriter writer, byte operation, Vector3 value)
    {
        writer.Write(operation);
        writer.Write(value.X);
        writer.Write(value.Y);
        writer.Write(value.Z);
    }
}
