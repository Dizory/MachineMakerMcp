namespace MachineMakerMcp.Tests;

public sealed class ChPartitionTests
{
    [Fact]
    public void SplitSleeveKeepsTheBoreOpenAndTheWallSolid()
    {
        var sleeve = new KinematicSolidMesh();
        sleeve.Sleeve(12, -6, 6, bore: 8, segments: 32);
        var source = sleeve.Encode([.5,.5,.5], default);
        var result = ChWorker.Generate(source, 2, default, maxHulls: 12);
        Assert.Equal("convexParts", result.Approximation);
        Assert.InRange(result.Geometry.Hulls, 2, 12);
        var matrix = SwissHulls.ValidateOsd(source, default);
        var pieces = ChGeometry.Decode(result.Data, matrix, default);
        Assert.Equal(result.Geometry.Hulls, pieces.Length);
        HullContact.Hull Probe(double x)
        {
            var probe = new KinematicSolidMesh();
            probe.Box([x,0,0],[2,2,2]);
            return Assert.Single(ChGeometry.Decode(ChWorker.Generate(probe.Encode([.5,.5,.5], default),
                1, default).Data, matrix, default));
        }
        var bore = Probe(0);
        var wall = Probe(10);
        Assert.All(pieces, p => Assert.Equal("separated", HullContact.Compare(p, bore, .001, default).Status));
        Assert.Contains(pieces, p => HullContact.Compare(p, wall, .001, default).Status == "overlap");
    }
}
