using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class StepFacetMetricsTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1e12, false)]
    [InlineData(1e12, true)]
    public void MeasuresClosedTetrahedronInRootMillimeters(double offset, bool reverse)
    {
        double[][] points =
        [
            [offset, -offset, 2 * offset],
            [offset + 2, -offset, 2 * offset],
            [offset, -offset + 3, 2 * offset],
            [offset, -offset, 2 * offset + 6]
        ];
        var result = Measure(Tetrahedron(points, reverse));

        Assert.Equal(new[] { 20, 22 }, result.Path);
        Assert.Equal(13, result.DefinitionId);
        Assert.Equal(100, result.SolidId);
        Assert.Equal(4, result.FaceCount);
        Assert.Equal(4, result.TriangleCount);
        Assert.Equal(points[0], result.MinMm);
        Assert.Equal(new[] { offset + 2, -offset + 3, 2 * offset + 6 }, result.MaxMm);
        Assert.Equal(18 + Math.Sqrt(126), result.SurfaceAreaMm2, precision: 12);
        Assert.Equal(6, result.EdgeCount);
        Assert.Equal(0, result.BoundaryEdgeCount);
        Assert.Equal(0, result.InconsistentEdgeCount);
        Assert.Equal(0, result.NonManifoldEdgeCount);
        Assert.Equal(reverse ? -6.0 : 6.0, Assert.IsType<double>(result.SignedVolumeMm3), precision: 12);
    }

    [Fact]
    public void OmitsOnlyTheQuadrilateralDiagonalOccurrences()
    {
        double[][] points = [[0, 0, 0], [1, 0, 0], [1, 1, 0], [0, 1, 0], [0, 0, 1], [0, 0, -1]];
        var result = Measure(
            Triangle(10, points, 0, 1, 2),
            Triangle(10, points, 0, 2, 3),
            Triangle(11, points, 0, 2, 4),
            Triangle(12, points, 2, 0, 5));

        Assert.Equal(3, result.FaceCount);
        Assert.Equal(4, result.TriangleCount);
        Assert.Equal(1 + Math.Sqrt(2), result.SurfaceAreaMm2, precision: 12);
        Assert.Equal(9, result.EdgeCount);
        Assert.Equal(8, result.BoundaryEdgeCount);
        Assert.Equal(0, result.InconsistentEdgeCount);
        Assert.Equal(0, result.NonManifoldEdgeCount);
        Assert.Null(result.SignedVolumeMm3);
    }

    [Fact]
    public void UsesPointIdsForCoincidentEdges()
    {
        double[][] points = [[0, 0, 0], [1, 0, 0], [0, 1, 0], [0, 0, 0], [1, 0, 0], [0, -1, 0]];
        var result = Measure(Triangle(10, points, 0, 1, 2), Triangle(11, points, 4, 3, 5));

        Assert.Equal(6, result.EdgeCount);
        Assert.Equal(6, result.BoundaryEdgeCount);
        Assert.Equal(0, result.InconsistentEdgeCount);
        Assert.Equal(0, result.NonManifoldEdgeCount);
        Assert.Null(result.SignedVolumeMm3);
    }

    [Theory]
    [InlineData(false, 3, 0)]
    [InlineData(true, 0, 3)]
    public void InvalidatesVolumeForEdgeFaultsWithoutBoundaryEdges(
        bool addFace, int inconsistent, int nonManifold)
    {
        double[][] points = [[0, 0, 0], [1, 0, 0], [0, 1, 0], [0, 0, 1]];
        var triangles = Tetrahedron(points, reverse: false);
        if (addFace)
            triangles = [.. triangles, Triangle(14, points, 0, 2, 1)];
        else
            triangles[0] = Triangle(10, points, 0, 1, 2);
        var result = Measure(triangles);

        Assert.Equal(6, result.EdgeCount);
        Assert.Equal(0, result.BoundaryEdgeCount);
        Assert.Equal(inconsistent, result.InconsistentEdgeCount);
        Assert.Equal(nonManifold, result.NonManifoldEdgeCount);
        Assert.Null(result.SignedVolumeMm3);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(1e200)]
    [InlineData(1e-200)]
    public void RejectsNonFiniteCoordinatesOrUnrepresentableArea(double coordinate)
    {
        double[][] points = [[0, 0, 0], [coordinate, 0, 0], [0, coordinate, 0]];
        var error = Assert.Throws<McpException>(() => Measure(Triangle(10, points, 0, 1, 2)));

        Assert.Equal("STEP_FACET_RANGE", error.Message);
    }

    [Fact]
    public void RejectsOverflowingVolumeWithFiniteArea()
    {
        double[][] points = [[0, 0, 0], [1e105, 0, 0], [0, 1e105, 0], [0, 0, 1e105]];
        var error = Assert.Throws<McpException>(() => Measure(Tetrahedron(points, reverse: false)));

        Assert.Equal("STEP_FACET_RANGE", error.Message);
    }

    [Fact]
    public void HonorsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        double[][] points = [[0, 0, 0], [1, 0, 0], [0, 1, 0]];
        var part = new StepFacets.Part([20, 22], 13, 100, [Triangle(10, points, 0, 1, 2)]);

        Assert.Throws<OperationCanceledException>(() => StepFacetMetrics.Measure(part, cancellation.Token));
    }

    private static StepFacetMetrics.Summary Measure(params StepFacets.Triangle[] triangles) =>
        StepFacetMetrics.Measure(new StepFacets.Part([20, 22], 13, 100, triangles), CancellationToken.None);

    private static StepFacets.Triangle[] Tetrahedron(double[][] points, bool reverse)
    {
        StepFacets.Triangle Face(int id, int a, int b, int c) =>
            reverse ? Triangle(id, points, a, c, b) : Triangle(id, points, a, b, c);

        return [Face(10, 0, 2, 1), Face(11, 0, 1, 3), Face(12, 0, 3, 2), Face(13, 1, 2, 3)];
    }

    private static StepFacets.Triangle Triangle(int faceId, double[][] points, int a, int b, int c) =>
        new(faceId, [101 + a, 101 + b, 101 + c], [points[a], points[b], points[c]]);
}
