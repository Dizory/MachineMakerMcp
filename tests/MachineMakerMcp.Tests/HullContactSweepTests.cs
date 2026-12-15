namespace MachineMakerMcp.Tests;

public class HullContactSweepTests
{
    [Fact]
    public void FindsOverlapBetweenSeparatedEndpoints()
    {
        var cube = new HullContact.Hull(
        [
            [0, 0, 0], [1, 0, 0], [1, 1, 0], [0, 1, 0],
            [0, 0, 1], [1, 0, 1], [1, 1, 1], [0, 1, 1]
        ],
        [
            [0, 2, 1], [0, 3, 2], [4, 5, 6], [4, 6, 7], [0, 1, 5], [0, 5, 4],
            [1, 2, 6], [1, 6, 5], [2, 3, 7], [2, 7, 6], [3, 0, 4], [3, 4, 7]
        ]);
        var a = HullContact.Prepare(cube, default);
        var b = a with { Origin = new HullContact.Vector(-2, 0, 0) };
        var travel = new HullContact.Vector(8, 0, 0);
        long work = 1_000_000;

        Assert.Equal("separated", HullContact.Compare(a, b, 0, default).Status);
        Assert.Equal("separated", HullContact.Compare(a, b with { Origin = b.Origin + travel }, 0, default).Status);
        var result = HullContact.Sweep(a, b, travel, 0, default, ref work);

        Assert.Equal("overlap", result.Status);
        double fraction = Assert.IsType<double>(result.Fraction);
        Assert.Equal(0.25, fraction, 12);
        Assert.Equal("overlap", HullContact.Compare(a, b with { Origin = b.Origin + travel * fraction }, 0, default).Status);
    }
}
