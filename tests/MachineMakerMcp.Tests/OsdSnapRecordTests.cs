using System.Buffers.Binary;
using System.Text.Json;

namespace MachineMakerMcp.Tests;

public class OsdSnapRecordTests
{
    static readonly double[] Placement =
    [
        0, -1, 0, 10,
        0, 0, -1, 20,
        1, 0, 0, 30,
        0, 0, 0, 1
    ];

    [Theory]
    [InlineData(8, 6)]
    [InlineData(9, 9)]
    [InlineData(10, 13)]
    public void ReadsPackedLittleEndianDoublesAndPreservesLocalValues(byte opcode, int count)
    {
        double[] input = Enumerable.Range(1, count).Select(i => i * -0.25).ToArray();
        input[0] = -0.0;
        var buffer = new double[count + 1];
        buffer[count] = 123;

        OsdSnapRecord.Project(opcode, Payload(input), null, buffer);

        Assert.Equal(input, buffer[..count]);
        Assert.Equal(long.MinValue, BitConverter.DoubleToInt64Bits(buffer[0]));
        Assert.Equal(123d, buffer[count]);
    }

    [Fact]
    public void DescribesProjectedPoint()
    {
        JsonElement point = ProjectAndDescribe(8, [1, 2, 3, 4, -5, 6]);

        Assert.Equal(2, point.EnumerateObject().Count());
        AssertVector(point, "position", [8, 17, 31]);
        AssertVector(point, "normal", [5, -6, 4]);
    }

    [Fact]
    public void DescribesProjectedLineInEndpointOrder()
    {
        JsonElement line = ProjectAndDescribe(9, [1, 2, 3, 4, -5, 6, 7, 8, 9]);

        Assert.Equal(3, line.EnumerateObject().Count());
        AssertVector(line, "start", [8, 17, 31]);
        AssertVector(line, "end", [15, 14, 34]);
        AssertVector(line, "normal", [-8, -9, 7]);
    }

    [Fact]
    public void DescribesProjectedArcAndPreservesRadius()
    {
        JsonElement arc = ProjectAndDescribe(10, [1, 2, 3, 4, -5, 6, 0.125, 7, 8, 9, 10, 11, 12]);

        Assert.Equal(5, arc.EnumerateObject().Count());
        AssertVector(arc, "center", [8, 17, 31]);
        AssertVector(arc, "normal", [5, -6, 4]);
        Assert.Equal(0.125, arc.GetProperty("radius").GetDouble());
        AssertVector(arc, "start", [2, 11, 37]);
        AssertVector(arc, "end", [-1, 8, 40]);
    }

    [Theory]
    [InlineData(8, 48, 6)]
    [InlineData(9, 72, 9)]
    [InlineData(10, 104, 13)]
    public void RejectsWrongPayloadOrInsufficientCapacity(byte opcode, int size, int count)
    {
        Assert.Throws<InvalidDataException>(() => OsdSnapRecord.Project(opcode, new byte[size - 1], null, new double[count]));
        Assert.Throws<InvalidDataException>(() => OsdSnapRecord.Project(opcode, new byte[size + 1], null, new double[count]));
        Assert.Throws<InvalidDataException>(() => OsdSnapRecord.Project(opcode, new byte[size], null, new double[count - 1]));
        Assert.Throws<InvalidDataException>(() => OsdSnapRecord.Describe(opcode, new double[count - 1]));
    }

    [Fact]
    public void RejectsUnknownOpcode()
    {
        Assert.Throws<InvalidDataException>(() => OsdSnapRecord.Project(7, [], null, new double[13]));
        Assert.Throws<InvalidDataException>(() => OsdSnapRecord.Describe(11, new double[13]));
    }

    [Theory]
    [InlineData(0, double.NaN)]
    [InlineData(3, double.PositiveInfinity)]
    [InlineData(6, double.NegativeInfinity)]
    [InlineData(12, double.NaN)]
    public void RejectsNonFiniteComponentsIncludingArcRadius(int index, double value)
    {
        var input = new double[13];
        input[index] = value;

        Assert.Throws<InvalidDataException>(() => OsdSnapRecord.Project(10, Payload(input), null, new double[13]));
    }

    [Fact]
    public void RejectsOverflowDuringTranslation()
    {
        double[] placement = [.. Placement];
        placement[3] = double.MaxValue;
        byte[] payload = Payload(0, -double.MaxValue, 0, 0, 0, 1);

        Assert.Throws<InvalidDataException>(() => OsdSnapRecord.Project(8, payload, placement, new double[6]));
    }

    [Fact]
    public void RejectsOverflowDuringNormalRotation()
    {
        double cos = Math.Sqrt(0.5);
        double[] placement = [cos, -cos, 0, 0, cos, cos, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        byte[] payload = Payload(0, 0, 0, double.MaxValue, double.MaxValue, 0);

        Assert.Throws<InvalidDataException>(() => OsdSnapRecord.Project(8, payload, placement, new double[6]));
    }

    static JsonElement ProjectAndDescribe(byte opcode, double[] input)
    {
        var buffer = new double[13];
        OsdSnapRecord.Project(opcode, Payload(input), Placement, buffer);
        return JsonSerializer.SerializeToElement(OsdSnapRecord.Describe(opcode, buffer));
    }

    static void AssertVector(JsonElement record, string property, double[] expected) =>
        Assert.Equal(expected, record.GetProperty(property).Deserialize<double[]>());

    static byte[] Payload(params double[] values)
    {
        var payload = new byte[values.Length * sizeof(double)];
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteDoubleLittleEndian(payload.AsSpan(i * sizeof(double)), values[i]);
        return payload;
    }
}
