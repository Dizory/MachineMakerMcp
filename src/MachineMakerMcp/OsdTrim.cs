using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class OsdTrim
{
    internal static OsdMesh Cut(OsdMesh mesh, string axis, double minimum, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int coordinate = axis switch
        {
            "x" => 0,
            "y" => 1,
            "z" => 2,
            _ => throw new McpException("OSD_TRIM_INVALID_AXIS")
        };
        if (!double.IsFinite(minimum))
            throw new McpException("OSD_TRIM_INVALID_MINIMUM");
        CheckLimit(mesh.Vertices.Length);
        CheckLimit(mesh.Triangles.Length);

        var input = Weld(mesh, token);
        ValidateClosed(input.Vertices, input.Triangles, token);
        var vertices = new List<double[]>();
        var triangles = new List<int[]>();
        var kept = new int[input.Vertices.Length];
        Array.Fill(kept, -1);
        bool hasRemovedVertex = false;
        for (int i = 0; i < input.Vertices.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            double[] point = input.Vertices[i];
            if (point[coordinate] == minimum)
                throw new McpException("OSD_TRIM_TOUCHES_VERTEX");
            if (point[coordinate] < minimum)
                hasRemovedVertex = true;
            else
                kept[i] = AddVertex(point);
        }
        if (!hasRemovedVertex || vertices.Count == 0)
            throw new McpException("OSD_TRIM_NO_INTERSECTION");

        var intersections = new Dictionary<(int, int), int>();
        var boundary = new Dictionary<int, int>();
        var boundaryEnds = new HashSet<int>();
        Span<int> polygon = stackalloc int[4];
        foreach (int[] triangle in input.Triangles)
        {
            token.ThrowIfCancellationRequested();
            int count = 0;
            for (int i = 0; i < 3; i++)
            {
                int a = triangle[i], b = triangle[(i + 1) % 3];
                if (kept[a] >= 0)
                    polygon[count++] = kept[a];
                if ((kept[a] >= 0) != (kept[b] >= 0))
                    polygon[count++] = Intersect(a, b);
            }

            for (int i = 1; i + 1 < count; i++)
                AddTriangle(polygon[0], polygon[i], polygon[i + 1]);
            for (int i = 0; i < count; i++)
            {
                int a = polygon[i], b = polygon[(i + 1) % count];
                if (vertices[a][coordinate] == minimum && vertices[b][coordinate] == minimum)
                {
                    if (!boundary.TryAdd(a, b) || !boundaryEnds.Add(b))
                        throw new McpException("OSD_TRIM_INVALID_CONTOUR");
                }
            }
        }

        int[] contour = FollowContour(boundary, token);
        int center = AddVertex(CapCenter(vertices, contour, coordinate, minimum, token));
        // Reverse the retained faces' boundary edges to give the cap consistent winding.
        for (int i = 0; i < contour.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            AddTriangle(contour[(i + 1) % contour.Length], contour[i], center);
        }
        ValidateClosed(vertices, triangles, token);
        return new OsdMesh(vertices.ToArray(), triangles.ToArray());

        int AddVertex(double[] point)
        {
            CheckLimit(vertices.Count + 1);
            vertices.Add(point);
            return vertices.Count - 1;
        }

        void AddTriangle(int a, int b, int c)
        {
            CheckLimit(triangles.Count + 1);
            triangles.Add([a, b, c]);
        }

        int Intersect(int a, int b)
        {
            var edge = a < b ? (a, b) : (b, a);
            if (intersections.TryGetValue(edge, out int index))
                return index;

            double[] first = input.Vertices[edge.Item1], second = input.Vertices[edge.Item2];
            double t = (minimum - first[coordinate]) / (second[coordinate] - first[coordinate]);
            var point = new double[3];
            for (int i = 0; i < 3; i++)
                point[i] = i == coordinate ? minimum : first[i] + t * (second[i] - first[i]);

            index = AddVertex(point);
            intersections.Add(edge, index);
            return index;
        }
    }

    private static OsdMesh Weld(OsdMesh mesh, CancellationToken token)
    {
        var indices = new Dictionary<(double, double, double), int>();
        var vertices = new List<double[]>();
        var remap = new int[mesh.Vertices.Length];
        Array.Fill(remap, -1);
        var triangles = new int[mesh.Triangles.Length][];
        for (int i = 0; i < triangles.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            int[] triangle = mesh.Triangles[i];
            if (triangle.Length != 3)
                throw new McpException("OSD_TRIM_INVALID_MESH");
            triangles[i] = [Map(triangle[0]), Map(triangle[1]), Map(triangle[2])];
        }
        return new OsdMesh(vertices.ToArray(), triangles);

        int Map(int index)
        {
            if ((uint)index >= (uint)remap.Length)
                throw new McpException("OSD_TRIM_INVALID_MESH");
            if (remap[index] >= 0)
                return remap[index];

            double[] point = mesh.Vertices[index];
            if (point.Length != 3 || !double.IsFinite(point[0]) ||
                !double.IsFinite(point[1]) || !double.IsFinite(point[2]))
                throw new McpException("OSD_TRIM_INVALID_MESH");
            var key = (point[0], point[1], point[2]);
            if (indices.TryAdd(key, vertices.Count))
                vertices.Add((double[])point.Clone());
            return remap[index] = indices[key];
        }
    }

    private static void ValidateClosed(IReadOnlyList<double[]> vertices,
        IReadOnlyList<int[]> triangles, CancellationToken token)
    {
        if (triangles.Count < 4)
            throw new McpException("OSD_TRIM_INVALID_MESH");

        var next = new Dictionary<(int, int), int>();
        var incident = new int[vertices.Count];
        var neighbor = new int[vertices.Count];
        foreach (int[] triangle in triangles)
        {
            token.ThrowIfCancellationRequested();
            int a = triangle[0], b = triangle[1], c = triangle[2];
            double[] p = vertices[a], q = vertices[b], r = vertices[c];
            double ux = q[0] - p[0], uy = q[1] - p[1], uz = q[2] - p[2];
            double vx = r[0] - p[0], vy = r[1] - p[1], vz = r[2] - p[2];
            double x = uy * vz - uz * vy, y = uz * vx - ux * vz, z = ux * vy - uy * vx;
            if ((x == 0 && y == 0 && z == 0) ||
                !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                throw new McpException("OSD_TRIM_INVALID_MESH");
            AddEdge(a, b, c);
            AddEdge(b, c, a);
            AddEdge(c, a, b);
        }

        // Every vertex must have one cyclic fan of incident faces.
        var visited = new bool[vertices.Count];
        var pending = new Stack<int>();
        pending.Push(0);
        visited[0] = true;
        int reached = 0;
        while (pending.TryPop(out int a))
        {
            token.ThrowIfCancellationRequested();
            reached++;
            int start = neighbor[a], b = start;
            int count = 0;
            do
            {
                token.ThrowIfCancellationRequested();
                if (!visited[b])
                {
                    pending.Push(b);
                    visited[b] = true;
                }
                if (!next.TryGetValue((b, a), out b) || ++count > incident[a])
                    throw new McpException("OSD_TRIM_INVALID_MESH");
            }
            while (b != start);
            if (count != incident[a])
                throw new McpException("OSD_TRIM_INVALID_MESH");
        }
        if (reached != vertices.Count)
            throw new McpException("OSD_TRIM_INVALID_MESH");

        void AddEdge(int a, int b, int c)
        {
            if (!next.TryAdd((a, b), c))
                throw new McpException("OSD_TRIM_INVALID_MESH");
            incident[a]++;
            neighbor[a] = b;
        }
    }

    private static int[] FollowContour(Dictionary<int, int> boundary, CancellationToken token)
    {
        if (boundary.Count < 3)
            throw new McpException("OSD_TRIM_INVALID_CONTOUR");

        var contour = new int[boundary.Count];
        int start = boundary.Keys.First(), current = start;
        for (int i = 0; i < contour.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            contour[i] = current;
            if (!boundary.TryGetValue(current, out current) || (current == start && i + 1 != contour.Length))
                throw new McpException("OSD_TRIM_INVALID_CONTOUR");
        }
        if (current != start)
            throw new McpException("OSD_TRIM_INVALID_CONTOUR");
        return contour;
    }

    private static double[] CapCenter(List<double[]> vertices, int[] contour, int axis,
        double minimum, CancellationToken token)
    {
        int u = (axis + 1) % 3, v = (axis + 2) % 3;
        double[] origin = vertices[contour[0]];
        double sumU = 0, sumV = 0;
        var distinct = new HashSet<(double, double)>();
        foreach (int index in contour)
        {
            token.ThrowIfCancellationRequested();
            double[] point = vertices[index];
            if (!distinct.Add((point[u], point[v])))
                throw new McpException("OSD_TRIM_INVALID_CONTOUR");
            sumU += point[u] - origin[u];
            sumV += point[v] - origin[v];
        }
        var center = new double[3];
        center[axis] = minimum;
        center[u] = origin[u] + sumU / contour.Length;
        center[v] = origin[v] + sumV / contour.Length;

        int winding = 0, direction = 0;
        for (int i = 0; i < contour.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            double[] a = vertices[contour[i]], b = vertices[contour[(i + 1) % contour.Length]],
                c = vertices[contour[(i + 2) % contour.Length]];
            double au = a[u] - center[u], av = a[v] - center[v];
            double bu = b[u] - center[u], bv = b[v] - center[v];
            double area = au * bv - av * bu;
            if (area == 0 || !double.IsFinite(area))
                throw new McpException("OSD_TRIM_INVALID_CONTOUR");
            if (i == 0)
                direction = Math.Sign(area);
            if (Math.Sign(area) != direction)
                throw new McpException("OSD_TRIM_INVALID_CONTOUR");

            double abU = b[u] - a[u], abV = b[v] - a[v];
            double bcU = c[u] - b[u], bcV = c[v] - b[v];
            double turn = abU * bcV - abV * bcU;
            double scale = (Math.Abs(abU) + Math.Abs(abV)) * (Math.Abs(bcU) + Math.Abs(bcV));
            // Intersections on a triangulated face can differ slightly from a straight line.
            if (direction * turn < -1e-12 * scale)
                throw new McpException("OSD_TRIM_INVALID_CONTOUR");
            if (av <= 0 && bv > 0 && area > 0)
                winding++;
            if (av > 0 && bv <= 0 && area < 0)
                winding--;
        }
        if (winding != direction)
            throw new McpException("OSD_TRIM_INVALID_CONTOUR");
        return center;
    }

    private static void CheckLimit(int count)
    {
        if (count > OsdMesh.Limit)
            throw new McpException("OSD_TRIM_LIMIT");
    }
}
