using System.Security.Cryptography;

namespace MachineMakerMcp.Tests;

public class OsdSurfaceOrderTests
{
    private static readonly double[] Identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
    private static readonly (float X, float Y, float Z) A = (0, 0, 0), B = (2, 0, 0),
        C = (0, 2, 0), D = (2, 2, 0), E = (1, 1, 0);

    [Fact]
    public void ExpandsAllModesAndPreservesStripParityAfterDegenerateTriangles()
    {
        var result = Measure(Identity,
            (4, [A, B, C, B, D, C]),
            (5, [A, B, B, C, D, E]),
            (5, [A, B, C]),
            (6, [A, B, D, C]));

        Assert.Equal(9, result.TriangleCount);
        Assert.Equal(2, result.DegenerateCount);
        Assert.Equal(Hash(A, B, C, B, D, C, A, B, B, B, B, C, B, C, D, D, C, E, A, B, C, A, B, D, A, D, C),
            result.OrderedSha256);
    }

    [Fact]
    public void DistinguishesInteriorPointsWithinIdenticalBounds()
    {
        var first = Measure(Identity, (6, [E, A, B, D, C, A]));
        var second = Measure(Identity, (6, [(0.5f, 1, 0), A, B, D, C, A]));
        Assert.Equal(first.TriangleCount, second.TriangleCount);
        Assert.NotEqual(first.OrderedSha256, second.OrderedSha256);
    }

    [Fact]
    public void HashesPlacedCoordinatesAtFloatPrecisionAndNormalizesNegativeZero()
    {
        double[] translated = [.. Identity];
        translated[3] = 10 + Math.ScaleB(1, -30);
        translated[7] = -20;
        translated[10] = -double.Epsilon;
        var placed = Measure(translated, (4, [(0, 0, 1), (2, 0, 1), (0, 2, 1)]));
        var baked = Measure(Identity, (4, [(10, -20, 0), (12, -20, 0), (10, -18, 0)]));
        Assert.Equal(Hash((10, -20, 0), (12, -20, 0), (10, -18, 0)), placed.OrderedSha256);
        Assert.Equal(baked, placed);
    }

    [Fact]
    public void RetainsAndCountsCollinearTrianglesAfterRounding()
    {
        double[] translated = [.. Identity];
        translated[3] = Math.ScaleB(1, 26);
        float shift = (float)translated[3];
        var result = Measure(translated, (4, [A, B, C]));
        Assert.Equal(1, result.TriangleCount);
        Assert.Equal(1, result.DegenerateCount);
        Assert.Equal(Hash((shift, 0, 0), (shift, 0, 0), (shift, 2, 0)), result.OrderedSha256);
    }

    [Fact]
    public void DistinguishesExactZeroAreaWhenCoordinateScalesDiffer()
    {
        var large = (float.MaxValue, float.MaxValue, 0f);
        var result = Measure(Identity, (4, [large, A, (1, 0, 0), large, A, (1, 1, 0)]));
        Assert.Equal(2, result.TriangleCount);
        Assert.Equal(1, result.DegenerateCount);
    }

    [Fact]
    public void CountsTrianglesWhenPlacementExceedsFloatRange()
    {
        double[] scaled = [.. Identity];
        scaled[0] = 1e100;
        var result = Measure(scaled, (4, [A, B, C, B, D, C]));
        Assert.Equal(2, result.TriangleCount);
        Assert.Null(result.DegenerateCount);
        Assert.Null(result.OrderedSha256);
    }

    [Fact]
    public void ReturnsNoHashForAnEmptySurface()
    {
        var result = Measure(Identity, (1, [A, B]));
        Assert.Equal(new OsdSurfaceOrder.Result(0, 0, null), result);
    }

    [Fact]
    public void HashesAcrossBufferBoundaries()
    {
        var points = Enumerable.Repeat(new[] { A, B, C }, 129).SelectMany(points => points).ToArray();
        var result = Measure(Identity, (4, points));
        Assert.Equal(129, result.TriangleCount);
        Assert.Equal(Hash(points), result.OrderedSha256);
    }

    private static OsdSurfaceOrder.Result Measure(double[] matrix, params (int Mode, (float X, float Y, float Z)[] Points)[] groups)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var header = new byte[101];
        "+SprutCAM: OpenGL stream file (version 2.00)"u8.CopyTo(header);
        writer.Write(header);
        writer.Write(2);
        writer.Write((byte)7);
        for (int column = 0; column < 4; column++)
            for (int row = 0; row < 4; row++)
                writer.Write(matrix[row * 4 + column]);
        foreach (var (mode, points) in groups)
        {
            writer.Write((byte)0);
            writer.Write(mode);
            foreach (var (x, y, z) in points)
            {
                writer.Write((byte)3);
                writer.Write(x);
                writer.Write(y);
                writer.Write(z);
            }
            writer.Write((byte)1);
        }
        byte[] data = stream.ToArray();
        var summary = OsdExchange.Read(data, default, out int matrixOffset);
        return OsdSurfaceOrder.Measure(data, matrixOffset, summary.matrixRowMajor, default);
    }

    private static string Hash(params (float X, float Y, float Z)[] points)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var (x, y, z) in points)
        {
            writer.Write(x);
            writer.Write(y);
            writer.Write(z);
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }
}
