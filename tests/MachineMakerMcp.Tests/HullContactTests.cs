using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class HullContactTests
{
    [Theory]
    [InlineData(3, 0, "separated", 1)]
    [InlineData(2, 0, "within_tolerance", 0)]
    [InlineData(1.5, 0, "overlap", -0.5)]
    [InlineData(2.125, 0.125, "within_tolerance", 0.125)]
    [InlineData(1.875, 0.125, "within_tolerance", -0.125)]
    public void ComparesCubesAlongX(double x, double tolerance, string status, double distance)
    {
        var a = Box();
        var b = Box((i, j, k) => [i + x, j, k]);

        var expected = new HullContact.Result(status, distance);
        Assert.Equal(expected, HullContact.Compare(a, b, tolerance, default));
        Assert.Equal(expected, HullContact.Compare(b, a, tolerance, default));
    }

    [Fact]
    public void UsesSignedEscapeDistanceForContainmentAndAcceptsReversedWinding()
    {
        var inner = Box((x, y, z) => [x * 0.25, y * 0.25, z * 0.25]);
        Array.ForEach(inner.Triangles, triangle => Array.Reverse(triangle));

        Assert.Equal(new HullContact.Result("overlap", -1.25), HullContact.Compare(Box(), inner, 0, default));
    }

    [Fact]
    public void FindsSeparationAlongAnEdgeCrossProductForRotatedBoxes()
    {
        var a = Box((x, y, z) => [x * 4, y * 0.25, z * 0.25]);
        double p = 1 / Math.Sqrt(3);
        double q = 1 / Math.Sqrt(2);
        var b = Box((x, y, z) =>
        [
            4 * x * p + (y + z) * p / 4,
            4 * x * p - (y + z) * p / 8 - (y - z) / 8 - q,
            4 * x * p - (y + z) * p / 8 + (y - z) / 8 + q
        ]);

        var result = HullContact.Compare(a, b, 0, default);

        Assert.Equal("separated", result.Status);
        Assert.Equal(1 - q, result.ProjectionMm, 12);
        Assert.Equal(result.ProjectionMm, HullContact.Compare(b, a, 0, default).ProjectionMm, 12);
    }

    [Fact]
    public void PreservesSmallSeparationFarFromTheCoordinateOrigin()
    {
        const double offset = 1e12;
        var a = Box((x, y, z) => [x + offset, y - offset, z + offset]);
        var b = Box((x, y, z) => [x + offset + 2.125, y - offset, z + offset]);

        Assert.Equal(new HullContact.Result("separated", 0.125), HullContact.Compare(a, b, 0, default));
    }

    [Fact]
    public void AllowsUnusedInteriorPointButRejectsAnExteriorOne()
    {
        var cube = Box();
        var redundant = cube with { Vertices = [.. cube.Vertices, [0.1, 0.2, 0.3]] };
        var offset = Box((x, y, z) => [x + 3, y, z]);
        Assert.Equal(new HullContact.Result("separated", 1), HullContact.Compare(redundant, offset, 0, default));
        redundant.Vertices[^1][0] = 2;
        Assert.Throws<InvalidDataException>(() => HullContact.Prepare(redundant, default));
    }

    [Fact]
    public void IgnoresUnusedVerticesInTheProjectionEvenAtTheValidationTolerance()
    {
        const double tolerance = 1e-13;
        var cube = Box();
        var withUnusedPoint = new HullContact.Hull(
            [[1 + 1e-12, 0, 0], .. cube.Vertices],
            cube.Triangles.Select(triangle => triangle.Select(index => index + 1).ToArray()).ToArray());
        var other = Box((x, y, z) => [x + 2 + 4e-13, y, z]);

        var expected = HullContact.Compare(cube, other, tolerance, default);
        Assert.Equal("separated", expected.Status);
        Assert.Equal(expected, HullContact.Compare(withUnusedPoint, other, tolerance, default));
    }

    [Fact]
    public void RejectsUnusedVertexOutsideAnObliqueFaceAndInsideTheBounds()
    {
        var tetrahedron = new HullContact.Hull(
            [[0, 0, 0], [1, 0, 0], [0, 1, 0], [0, 0, 1], [0.75, 0.75, 0.75]],
            [[0, 2, 1], [0, 1, 3], [0, 3, 2], [1, 2, 3]]);

        Assert.Throws<InvalidDataException>(() => HullContact.Prepare(tetrahedron, default));
    }

    [Fact]
    public void RejectsOpenAndNonManifoldSurfaces()
    {
        var cube = Box();
        Assert.Throws<InvalidDataException>(() => HullContact.Prepare(cube with { Triangles = cube.Triangles[1..] }, default));
        Assert.Throws<InvalidDataException>(() => HullContact.Prepare(cube with { Triangles = [.. cube.Triangles, cube.Triangles[0]] }, default));
        Array.Reverse(cube.Triangles[0]);
        Assert.Throws<InvalidDataException>(() => HullContact.Prepare(cube, default));
    }

    [Fact]
    public void RejectsNonconvexAndFlatSurfaces()
    {
        var dented = Box();
        dented.Vertices[6] = [0, 0, 0];
        Assert.Throws<InvalidDataException>(() => HullContact.Prepare(dented, default));

        var flat = new HullContact.Hull(
            [[0, 0, 0], [1, 0, 0], [0, 1, 0], [1, 1, 0]],
            [[0, 2, 1], [0, 1, 3], [0, 3, 2], [1, 2, 3]]);
        Assert.Throws<InvalidDataException>(() => HullContact.Prepare(flat, default));
    }

    [Fact]
    public void RejectsInvalidIndicesAndNonfiniteCoordinates()
    {
        var cube = Box();
        cube.Triangles[0][0] = -1;
        Assert.Throws<InvalidDataException>(() => HullContact.Prepare(cube, default));

        cube = Box();
        cube.Vertices[0][0] = double.NaN;
        Assert.Throws<InvalidDataException>(() => HullContact.Prepare(cube, default));
    }

    [Fact]
    public void BoundsHullSizeAndSharedPairWork()
    {
        var cube = Box();
        var oversized = cube with { Vertices = new double[4097][] };
        Assert.Equal("CH_CONTACT_LIMIT", Assert.Throws<McpException>(() => HullContact.Prepare(oversized, default)).Message);

        var prepared = HullContact.Prepare(cube, default);
        long work = 1_000_000;
        HullContact.Compare(prepared, prepared, 0, default, ref work);
        long consumed = 1_000_000 - work;
        Assert.True(consumed > 0);

        work = consumed - 1;
        var error = Assert.Throws<McpException>(() => HullContact.Compare(prepared, prepared, 0, default, ref work));
        Assert.Equal("CH_CONTACT_LIMIT", error.Message);
        Assert.Equal(consumed - 1, work);
    }

    [Fact]
    public void HonorsCancellationBeforeValidationAndProjection()
    {
        var cube = Box();
        var prepared = HullContact.Prepare(cube, default);
        using var source = new CancellationTokenSource();
        source.Cancel();

        var prepareError = Assert.Throws<OperationCanceledException>(() => HullContact.Prepare(cube, source.Token));
        var compareError = Assert.Throws<OperationCanceledException>(() => HullContact.Compare(prepared, prepared, 0, source.Token));
        Assert.Equal(source.Token, prepareError.CancellationToken);
        Assert.Equal(source.Token, compareError.CancellationToken);
    }

    private static HullContact.Hull Box(Func<double, double, double, double[]>? place = null)
    {
        place ??= (x, y, z) => [x, y, z];
        return new HullContact.Hull(
        [
            place(-1, -1, -1), place(1, -1, -1), place(1, 1, -1), place(-1, 1, -1),
            place(-1, -1, 1), place(1, -1, 1), place(1, 1, 1), place(-1, 1, 1)
        ],
        [
            [0, 2, 1], [0, 3, 2], [4, 5, 6], [4, 6, 7], [0, 1, 5], [0, 5, 4],
            [1, 2, 6], [1, 6, 5], [2, 3, 7], [2, 7, 6], [3, 0, 4], [3, 4, 7]
        ]);
    }
}
