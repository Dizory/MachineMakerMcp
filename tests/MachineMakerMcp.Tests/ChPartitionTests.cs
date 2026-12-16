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

    [Fact]
    public void WallAlignedCutPreservesOffCenterRecessWithTwoHulls()
    {
        double[][] profile =
        [
            [0,0,0], [1,0,0], [2,0,0], [5,0,0], [6,0,0], [8,0,0], [10,0,0],
            [10,1,0], [10,2,0], [10,3,0], [4,3,0], [4,5,0], [4,6,0], [4,8,0], [4,10,0], [0,10,0]
        ];
        int n = profile.Length;
        var vertices = profile.Concat(profile.Select(p => new[] { p[0], p[1], 2d })).ToArray();
        var faces = new List<int[]>();
        foreach (var (a,b,c) in StepPolygon.Split(profile, [0,0,1], [n], default))
        {
            faces.Add([c,b,a]);
            faces.Add([a+n,b+n,c+n]);
        }
        for (int i = 0; i < n; i++)
        {
            int j = (i+1)%n;
            faces.Add([i,j,j+n]);
            faces.Add([i,j+n,i+n]);
        }
        var pieces = ChPartition.Build(new OsdMesh(vertices, faces.ToArray()), 256, 2, default);
        Assert.Equal(2, pieces.Length);

        string Contact(ChStandaloneHull.Result piece, double x, double y)
        {
            var box = new KinematicSolidMesh();
            box.Box([x,y,1],[.1,.1,.1]);
            var source = box.Encode([.5,.5,.5], default);
            var matrix = SwissHulls.ValidateOsd(source, default);
            var probe = Assert.Single(ChGeometry.Decode(ChWorker.Generate(source, 1, default).Data, matrix, default));
            return HullContact.Compare(piece.Geometry, probe, .001, default).Status;
        }

        Assert.All(pieces, p => Assert.Equal("separated", Contact(p, 4.1, 3.1)));
        Assert.Contains(pieces, p => Contact(p, 3.9, 3.1) == "overlap");
        Assert.Contains(pieces, p => Contact(p, 4.1, 2.9) == "overlap");

        faces.RemoveAt(faces.Count - 1);
        var open = OsdMeshWriter.Encode(new OsdMesh(vertices, faces.ToArray()),
            [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1], "SprutCAM", [.5,.5,.5], default);
        var fallback = ChWorker.Generate(open, 2, default, maxHulls: 2);
        Assert.Equal(1, fallback.Geometry.Hulls);
        Assert.Equal("convexHull", fallback.Approximation);
        Assert.Equal("partitionUnavailable", fallback.FallbackReason);
    }
}
