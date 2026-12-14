namespace MachineMakerMcp.Tests;

public sealed class StepGeometryTests
{
    private static readonly (float X, float Y, float Z)[] Points =
    [
        (11, 22, 33), (16, 22, 33), (11, 29, 33), (11, 22, 44),
        (13.5f, 22, 33), (11, 25.5f, 33), (11, 22, 38.5f),
        (13.5f, 25.5f, 33), (13.5f, 22, 38.5f), (11, 25.5f, 38.5f)
    ];

    [Theory]
    [InlineData(false, 12, 0)]
    [InlineData(true, 24, 28)]
    public void MeasuresVerticesInBothStepProfiles(bool refined, int surfaceVertices, int lineVertices)
    {
        var measured = StepGeometry.Measure(Stream(refined));

        Assert.Equal(surfaceVertices, measured.SurfaceVertices);
        Assert.Equal(new double[] { 11, 22, 33 }, measured.Min);
        Assert.Equal(new double[] { 16, 29, 44 }, measured.Max);
        Assert.Equal(new double[] { 5, 7, 11 }, measured.Extent);
        Assert.Equal(lineVertices, measured.LineVertices);

        int[] order = refined ? [0, 6, 3, 5, 9, 2, 4, 8, 7, 1] : [0, 3, 2, 1];
        Assert.Equal(order.Length, measured.Points.Length);
        for (int i = 0; i < order.Length; i++)
        {
            var (x, y, z) = Points[order[i]];
            Assert.Equal(new double[] { x, y, z }, measured.Points[i]);
        }
    }

    [Fact]
    public void IncludesLineOnlyCoordinatesAndWidensBeforeCalculatingExtent()
    {
        var measured = StepGeometry.Measure(Stream(refined: true, pointOverride: index => index switch
        {
            1 => (float.MinValue, 22, 33),
            9 => (float.MaxValue, 25.5f, 38.5f),
            _ => Points[index]
        }));

        Assert.Equal((double)float.MinValue, measured.Min[0]);
        Assert.Equal((double)float.MaxValue, measured.Max[0]);
        Assert.Equal(2d * float.MaxValue, measured.Extent[0]);
    }

    [Fact]
    public void EmptyLineLoopAfterVersion19TrianglesAddsNoCoordinates()
    {
        byte[] mesh = Stream();
        var empty = StepGeometry.Measure([.. mesh, 0, 2, 0, 0, 0, 1]);
        Assert.Equal(0, empty.LineVertices);
        Assert.Equal(4, empty.Points.Length);
        byte[] single = [.. mesh, 0, 2, 0, 0, 0, 3, .. new byte[12], 1];
        Assert.Throws<InvalidDataException>(() => StepGeometry.Measure(single));
    }

    [Fact]
    public void RejectsTruncatedRecord()
    {
        var data = Stream();
        Assert.Throws<InvalidDataException>(() => StepGeometry.Measure(data[..^1]));
    }

    [Theory]
    [InlineData(0, 0d)]
    [InlineData(1, 0.125d)]
    public void RejectsMissingOrNonidentityMatrix(int matrixCount, double translation)
    {
        var data = Stream(matrixCount: matrixCount, translation: translation);
        Assert.Throws<InvalidDataException>(() => StepGeometry.Measure(data));
    }

    [Fact]
    public void RejectsDuplicateMatrix()
    {
        var data = Stream(matrixCount: 2);
        Assert.Throws<InvalidDataException>(() => StepGeometry.Measure(data));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsNonfiniteVertex(bool refined)
    {
        int badIndex = refined ? 9 : 0;
        var data = Stream(refined, pointOverride: index => index == badIndex
            ? (0, float.NaN, 0)
            : Points[index]);
        Assert.Throws<InvalidDataException>(() => StepGeometry.Measure(data));
    }

    [Fact]
    public void RejectsWrongVertexCount()
    {
        var data = Stream(wrongCount: true);
        Assert.Throws<InvalidDataException>(() => StepGeometry.Measure(data));
    }

    [Fact]
    public void RejectsMoreThanTenUniqueVertices()
    {
        int appearances = 0;
        var data = Stream(refined: true, pointOverride: index => index == 0 && appearances++ == 1
            ? (12, 23, 34)
            : Points[index]);
        Assert.Throws<InvalidDataException>(() => StepGeometry.Measure(data));
    }

    [Fact]
    public void RejectsVertexOutsidePrimitive()
    {
        var data = Stream(vertexOutsidePrimitive: true);
        Assert.Throws<InvalidDataException>(() => StepGeometry.Measure(data));
    }

    [Fact]
    public void RejectsUnsupportedPrimitiveMode()
    {
        var data = Stream(surfaceMode: 1);
        Assert.Throws<InvalidDataException>(() => StepGeometry.Measure(data));
    }

    private static byte[] Stream(bool refined = false, int matrixCount = 1, double translation = 0,
        Func<int, (float X, float Y, float Z)>? pointOverride = null, bool wrongCount = false,
        bool vertexOutsidePrimitive = false, int surfaceMode = 4)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        var title = "OpenGL stream file (version 2.00)"u8;
        writer.Write((byte)title.Length);
        writer.Write(title);
        writer.Write(new byte[100 - title.Length]);
        writer.Write(2);

        // Box, SnapPoint, and SnapLine contain coordinates well outside the mesh.
        foreach (var (opcode, values) in new (byte, int)[] { (6, 8), (8, 6), (9, 9) })
        {
            writer.Write(opcode);
            for (int i = 0; i < values; i++) writer.Write(-1000d);
        }

        if (vertexOutsidePrimitive) Vertex(0);
        if (refined)
        {
            Block(surfaceMode, [0, 4, 5, 4, 1, 7, 5, 7, 2, 4, 7, 5, 0, 3, 4, 4, 3, 1, 1, 3, 2]);
            Block(6, [2, 3, 0]);
            Block(2, [0, 4, 1, 8, 3, 6, 0, 5, 2, 9, 3, 8, 1, 7]);
            Block(3, [0, 4, 1, 7, 2, 5, 0, 6, 3, 9, 2, 7, 1, 8]);
        }
        else
        {
            Block(surfaceMode, [0, 1, 2, 0, 3, 1, 0, 2, 3]);
            if (!wrongCount) Block(surfaceMode, [1, 3, 2]);
        }

        for (int m = 0; m < matrixCount; m++)
        {
            writer.Write((byte)7);
            for (int i = 0; i < 16; i++)
                writer.Write(i % 5 == 0 ? 1d : i == 12 ? translation : 0d);
        }

        return buffer.ToArray();

        void Block(int mode, int[] indices)
        {
            writer.Write((byte)0);
            writer.Write(mode);
            foreach (int index in indices) Vertex(index);
            writer.Write((byte)1);
        }

        void Vertex(int index)
        {
            var (x, y, z) = pointOverride?.Invoke(index) ?? Points[index];
            writer.Write((byte)3);
            writer.Write(x);
            writer.Write(y);
            writer.Write(z);
        }
    }
}
