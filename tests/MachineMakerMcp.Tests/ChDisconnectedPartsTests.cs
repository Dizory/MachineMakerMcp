namespace MachineMakerMcp.Tests;

public sealed class ChDisconnectedPartsTests
{
    [Fact]
    public void SeparatesClosedBodiesWithOverlappingBoundsAndWeldsIdenticalCoordinates()
    {
        var mesh = new KinematicSolidMesh();
        mesh.Box([-4, 4, 0], [80, 4, 4], Math.PI / 4);
        mesh.Box([4, -4, 0], [80, 4, 4], Math.PI / 4);
        var source = mesh.Encode([.5, .5, .5], default);
        double[] matrix = SwissHulls.ValidateOsd(source, default);
        var result = ChWorker.Generate(source, 1, default, maxHulls: 2);
        Assert.Equal("convexParts", result.Approximation);
        Check(ChGeometry.Decode(result.Data, matrix, default));

        var decoded = OsdMesh.Decode(source, placed: false, default);
        var faceCorners = decoded.Triangles.SelectMany(t => t.Select(index => decoded.Vertices[index])).ToArray();
        var individualFaces = Enumerable.Range(0, decoded.Triangles.Length)
            .Select(i => new[] { i * 3, i * 3 + 1, i * 3 + 2 }).ToArray();
        var independentlyIndexed = new OsdMesh(faceCorners, individualFaces);
        Check(ChPartition.Build(independentlyIndexed, 128, 2, default).Select(part => part.Geometry).ToArray());

        var whole = ChWorker.Generate(source, 1, default, maxHulls: 1);
        var single = Assert.Single(ChGeometry.Decode(whole.Data, matrix, default));
        Assert.Equal("overlap", HullContact.Compare(single, Probe(0, 0), .001, default).Status);

        // The extra closed component needs multiple convex hulls for its bore.
        mesh.Sleeve(12, 44, 56, bore: 8, segments: 32);
        var withSleeve = ChWorker.Generate(mesh.Encode([.5, .5, .5], default), 2, default, maxHulls: 12);
        var refined = ChGeometry.Decode(withSleeve.Data, matrix, default);
        Assert.InRange(refined.Length, 4, 12);
        var bore = Probe(0, 0, 50);
        var wall = Probe(10, 0, 50);
        Assert.All(refined, hull => Assert.Equal("separated", HullContact.Compare(hull, bore, .001, default).Status));
        Assert.Contains(refined, hull => HullContact.Compare(hull, wall, .001, default).Status == "overlap");

        void Check(HullContact.Hull[] hulls)
        {
            Assert.Equal(2, hulls.Length);
            Assert.All(hulls, hull => Assert.Equal(8, hull.Vertices.Length));
            Assert.All(hulls, hull => Assert.Equal("separated", HullContact.Compare(hull, Probe(0, 0), .001, default).Status));
            foreach (var (x, y) in new[] { (-29, -21), (21, 29), (-21, -29), (29, 21) })
            {
                var probe = Probe(x, y);
                Assert.Single(hulls, hull => HullContact.Compare(hull, probe, .001, default).Status == "overlap");
            }
        }

        HullContact.Hull Probe(double x, double y, double z = 0)
        {
            var sample = new KinematicSolidMesh();
            sample.Box([x, y, z], [1, 1, 1]);
            var sampleOsd = sample.Encode([.5, .5, .5], default);
            return Assert.Single(ChGeometry.Decode(ChWorker.Generate(sampleOsd, 1, default).Data, matrix, default));
        }
    }
}
