using System.Buffers.Binary;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class OsdMeshTests
{
    [Theory]
    [InlineData(false, 2d, 4d, 5d)]
    [InlineData(true, 6d, 22d, 35d)]
    public void AppliesMatrixOnlyWhenPlaced(bool placed, double x, double y, double z)
    {
        double[] matrix = [0, -1, 0, 10, 1, 0, 0, 20, 0, 0, 1, 30, 0, 0, 0, 1];
        byte[] bytes = Osd(writer => Primitive(writer, 4, (2, 4, 5), (0, 0, 0), (1, 0, 0)), matrix);
        OsdMesh mesh = OsdMesh.Decode(bytes, placed, default);
        Assert.Equal(new double[] { x, y, z }, mesh.Vertices[0]);
        Assert.Equal(new[] { 0, 1, 2 }, Assert.Single(mesh.Triangles));
    }

    [Fact]
    public void PreservesModeBoundariesAndIndicesAcrossGroups()
    {
        byte[] bytes = Osd(writer =>
        {
            Primitive(writer, 4, (0, 0, 0), (1, 0, 0), (2, 1, 0), (2, 1, 0), (1, 0, 0), (3, 0, 0));
            Primitive(writer, 5, (0, 0, 0), (1, 0, 0), (1, 0, 0), (2, 1, 0), (3, 0, 0), (0, 0, 0));
            Primitive(writer, 5, (3, 0, 0), (2, 1, 0), (1, 0, 0));
            Primitive(writer, 6, (3, 0, 0), (1, 0, 0), (2, 1, 0), (0, 0, 0));
        });

        OsdMesh mesh = OsdMesh.Decode(bytes, false, default);
        Assert.Equal(4, mesh.Vertices.Length);
        Assert.Collection(mesh.Triangles,
            triangle => Assert.Equal(new[] { 0, 1, 2 }, triangle),
            triangle => Assert.Equal(new[] { 2, 1, 3 }, triangle),
            triangle => Assert.Equal(new[] { 0, 1, 1 }, triangle),
            triangle => Assert.Equal(new[] { 1, 1, 2 }, triangle),
            triangle => Assert.Equal(new[] { 1, 2, 3 }, triangle),
            triangle => Assert.Equal(new[] { 3, 2, 0 }, triangle),
            triangle => Assert.Equal(new[] { 3, 2, 1 }, triangle),
            triangle => Assert.Equal(new[] { 3, 1, 2 }, triangle),
            triangle => Assert.Equal(new[] { 3, 2, 0 }, triangle));
    }

    [Fact]
    public void ExcludesLinesAndSnaps()
    {
        byte[] bytes = Osd(writer =>
        {
            Primitive(writer, 1, (0, 0, 0), (1, 0, 0));
            writer.Write((byte)9);
            writer.Write(new byte[72]);
        });
        OsdMesh mesh = OsdMesh.Decode(bytes, false, default);
        Assert.Empty(mesh.Vertices);
        Assert.Empty(mesh.Triangles);
    }

    [Fact]
    public void ValidatesIncompletePrimitivesBeforeDecoding()
    {
        byte[] bytes = Osd(writer => Primitive(writer, 4, (0, 0, 0), (1, 0, 0)));
        Assert.Throws<InvalidDataException>(() => OsdMesh.Decode(bytes, false, default));
    }

    [Fact]
    public void HonorsTriangleLimitIncludingDegenerateTriangles()
    {
        byte[] Data(int count) => Osd(writer =>
        {
            writer.Write((byte)0);
            writer.Write(6);
            for (int i = 0; i < count + 2; i++)
                Vertex(writer, (0, 0, 0));
            writer.Write((byte)1);
        });

        OsdMesh mesh = OsdMesh.Decode(Data(OsdMesh.Limit), false, default);
        Assert.Single(mesh.Vertices);
        Assert.Equal(OsdMesh.Limit, mesh.Triangles.Length);
        var exception = Assert.Throws<McpException>(() =>
            OsdMesh.Decode(Data(OsdMesh.Limit + 1), false, default));
        Assert.Equal("OSD_MESH_LIMIT", exception.Message);
    }

    private static byte[] Osd(Action<BinaryWriter> payload, double[]? matrix = null)
    {
        matrix ??= [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var header = new byte[105];
        "+SprutCAM: OpenGL stream file (version 2.00)"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(101), 2);
        writer.Write(header);
        writer.Write((byte)7);
        for (int column = 0; column < 4; column++)
            for (int row = 0; row < 4; row++)
                writer.Write(matrix[row * 4 + column]);
        payload(writer);
        return stream.ToArray();
    }

    private static void Primitive(BinaryWriter writer, int mode, params (float X, float Y, float Z)[] points)
    {
        writer.Write((byte)0);
        writer.Write(mode);
        foreach (var point in points) Vertex(writer, point);
        writer.Write((byte)1);
    }

    private static void Vertex(BinaryWriter writer, (float X, float Y, float Z) point)
    {
        writer.Write((byte)3);
        writer.Write(point.X);
        writer.Write(point.Y);
        writer.Write(point.Z);
    }
}
