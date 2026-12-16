using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class ChStandaloneTests
{
    private static double[] Identity => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    [Fact]
    public void WritesClosedTetrahedronAndAppliesOsdPlacementOnce()
    {
        // A tetrahedron with a dent around the fifth point. The CH encloses the dent.
        var source = new OsdMesh([[0, 0, 0], [3, 0, 0], [0, 4, 0], [0, 0, 5], [.5, .5, .5]],
            [[0, 2, 1], [0, 1, 3], [0, 3, 2], [1, 2, 4], [2, 3, 4], [3, 1, 4]]);
        double[] transform = [0, -1, 0, 60, 1, 0, 0, -20, 0, 0, 1, 7, 0, 0, 0, 1];
        byte[] osd = OsdMeshWriter.Encode(source, transform, "SprutCAM", [.5, .5, .5], default);

        var output = ChWorker.Generate(osd, 1, default);
        Assert.Equal("convexHull", output.Approximation);
        Assert.Null(output.FallbackReason);
        Assert.Equal(new ChStream.Summary(1, 1, 1, 4, 4), output.Geometry);
        var hull = Assert.Single(ChGeometry.Decode(output.Data, transform, default));
        double[][] expected = [[60, -20, 7], [60, -17, 7], [56, -20, 7], [60, -20, 12]];
        Assert.All(expected, point => Assert.Contains(hull.Vertices, vertex => vertex.SequenceEqual(point)));
        Assert.Equal(4, HullContact.Prepare(hull, default).Points.Length);
        Assert.Equal(output.Data, ChWorker.Generate(osd, 1, default).Data);
    }

    [Fact]
    public void AppliesConservativeBoxOnlyWhenThePresetVertexBudgetIsExceeded()
    {
        var mesh = new KinematicSolidMesh();
        mesh.Sleeve(12, -5, 6, segments: 70);
        byte[] osd = mesh.Encode([.5, .5, .5], default);
        var low = ChWorker.Generate(osd, 1, default);
        Assert.Equal("orientedBoundingBox", low.Approximation);
        Assert.Equal("vertexLimit", low.FallbackReason);
        Assert.Equal(new ChStream.Summary(1, 1, 1, 8, 12), low.Geometry);
        var box = Assert.Single(ChGeometry.Decode(low.Data, Identity, default));
        Assert.All(OsdMesh.Decode(osd, false, default).Vertices, point =>
        {
            for (int i = 0; i < 3; i++) Assert.InRange(point[i], box.Vertices.Min(p => p[i]), box.Vertices.Max(p => p[i]));
        });

        var medium = ChWorker.Generate(osd, 2, default);
        Assert.Equal("convexHull", medium.Approximation);
        Assert.Equal(new ChStream.Summary(1, 2, 1, 140, 276), medium.Geometry);
    }

    [Fact]
    public void RejectsPlanarSurfaceWithoutInventingThickness()
    {
        var sheet = new OsdMesh([[0, 0, 0], [2, 0, 0], [0, 3, 0], [2, 3, 0]], [[0, 1, 2], [1, 3, 2]]);
        var bytes = OsdMeshWriter.Encode(sheet, Identity, "SprutCAM", [.5, .5, .5], default);
        Assert.Equal("CH_DEGENERATE_MESH", Assert.Throws<McpException>(() => ChWorker.Generate(bytes, 2, default)).Message);
    }
}
