using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class OsdTrimTests
{
    [Theory]
    [InlineData("x", 0)]
    [InlineData("y", 1)]
    [InlineData("z", 2)]
    public void CutsCubeAndClosesSection(string axis, int coordinate)
    {
        OsdMesh result = OsdTrim.Cut(Cube(), axis, 3, default);

        Assert.All(result.Vertices, point => Assert.InRange(point[coordinate], 3, 10));
        Assert.Equal(700, SignedVolume(result), 8);
        var edges = new Dictionary<(int, int), int>();
        foreach (int[] triangle in result.Triangles)
        {
            for (int i = 0; i < 3; i++)
            {
                var edge = (triangle[i], triangle[(i + 1) % 3]);
                Assert.True(edges.TryAdd(edge, 1));
            }
        }
        Assert.All(edges.Keys, edge => Assert.Contains((edge.Item2, edge.Item1), edges.Keys));
        Assert.Equal(8, result.Triangles.Count(triangle =>
            triangle.All(index => result.Vertices[index][coordinate] == 3)));
    }

    [Fact]
    public void WeldsCoincidentInputVertices()
    {
        OsdMesh cube = Cube();
        var vertices = cube.Triangles.SelectMany(triangle => triangle)
            .Select(index => (double[])cube.Vertices[index].Clone()).ToArray();
        int[][] triangles = cube.Triangles.Select((_, index) =>
            new[] { index * 3, index * 3 + 1, index * 3 + 2 }).ToArray();

        OsdMesh result = OsdTrim.Cut(new OsdMesh(vertices, triangles), "z", 3, default);

        Assert.Equal(700, SignedVolume(result), 8);
    }

    [Theory]
    [InlineData("X", 3, "OSD_TRIM_INVALID_AXIS")]
    [InlineData("x", double.NaN, "OSD_TRIM_INVALID_MINIMUM")]
    [InlineData("x", 0, "OSD_TRIM_TOUCHES_VERTEX")]
    [InlineData("x", 10, "OSD_TRIM_TOUCHES_VERTEX")]
    [InlineData("x", -1, "OSD_TRIM_NO_INTERSECTION")]
    [InlineData("x", 11, "OSD_TRIM_NO_INTERSECTION")]
    public void RejectsUnsupportedCut(string axis, double minimum, string error)
    {
        var exception = Assert.Throws<McpException>(() => OsdTrim.Cut(Cube(), axis, minimum, default));

        Assert.Contains(error, exception.Message);
    }

    [Fact]
    public void RejectsAnOpenMesh()
    {
        OsdMesh cube = Cube();
        var open = new OsdMesh(cube.Vertices, cube.Triangles[..^1]);

        var exception = Assert.Throws<McpException>(() => OsdTrim.Cut(open, "x", 3, default));

        Assert.Contains("OSD_TRIM_INVALID_MESH", exception.Message);
    }

    [Fact]
    public void RejectsInconsistentWinding()
    {
        OsdMesh cube = Cube();
        Array.Reverse(cube.Triangles[0]);

        var exception = Assert.Throws<McpException>(() => OsdTrim.Cut(cube, "x", 3, default));

        Assert.Contains("OSD_TRIM_INVALID_MESH", exception.Message);
    }

    [Fact]
    public void RejectsTwoSectionContoursInOneClosedMesh()
    {
        const int steps = 8;
        var vertices = new List<double[]>();
        var triangles = new List<int[]>();
        for (int i = 0; i < steps; i++)
        {
            double u = Math.Tau * i / steps;
            for (int j = 0; j < steps; j++)
            {
                double v = Math.Tau * j / steps;
                double radius = 4 + Math.Cos(v);
                vertices.Add([radius * Math.Cos(u), radius * Math.Sin(u), Math.Sin(v)]);
                int a = Index(i, j), b = Index(i + 1, j), c = Index(i + 1, j + 1), d = Index(i, j + 1);
                triangles.Add([a, b, c]);
                triangles.Add([a, c, d]);
            }
        }

        var torus = new OsdMesh(vertices.ToArray(), triangles.ToArray());
        var exception = Assert.Throws<McpException>(() => OsdTrim.Cut(torus, "z", 0.3, default));

        Assert.Contains("OSD_TRIM_INVALID_CONTOUR", exception.Message);

        static int Index(int i, int j) => i % steps * steps + j % steps;
    }

    [Fact]
    public void HonorsCancellation()
    {
        Assert.Throws<OperationCanceledException>(() =>
            OsdTrim.Cut(Cube(), "x", 3, new CancellationToken(canceled: true)));
    }

    private static OsdMesh Cube() => new(
        [
            [0, 0, 0], [10, 0, 0], [10, 10, 0], [0, 10, 0],
            [0, 0, 10], [10, 0, 10], [10, 10, 10], [0, 10, 10]
        ],
        [
            [0, 2, 1], [0, 3, 2], [4, 5, 6], [4, 6, 7],
            [0, 1, 5], [0, 5, 4], [1, 2, 6], [1, 6, 5],
            [2, 3, 7], [2, 7, 6], [3, 0, 4], [3, 4, 7]
        ]);

    private static double SignedVolume(OsdMesh mesh)
    {
        return mesh.Triangles.Sum(triangle =>
        {
            double[] a = mesh.Vertices[triangle[0]], b = mesh.Vertices[triangle[1]], c = mesh.Vertices[triangle[2]];
            return a[0] * (b[1] * c[2] - b[2] * c[1]) +
                a[1] * (b[2] * c[0] - b[0] * c[2]) +
                a[2] * (b[0] * c[1] - b[1] * c[0]);
        }) / 6;
    }
}
