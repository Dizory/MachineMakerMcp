using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicPosesTests
{
    [Fact]
    public void ComposesManualRotationAndLinearTravelAcrossBranches()
    {
        var defaults = Preview();
        var moved = Preview("""{"X1":24,"B":90}""");

        Assert.Equal("rowMajor", moved.GetProperty("matrixLayout").GetString());
        Assert.Equal("column", moved.GetProperty("vectorConvention").GetString());
        Assert.Equal(new double[] { 11, 0, 0 }, Coordinates(defaults, 1));
        Assert.Equal(new double[] { 11, 5, 0 }, Coordinates(defaults, 2));
        Assert.Equal(new double[] { 16, 0, 0 }, Coordinates(defaults, 4));
        Assert.Equal(new double[] { 15, 5, 0 }, Coordinates(moved, 2));
        Assert.Equal(new double[] { 17, 0, 0 }, Coordinates(moved, 3));
        Assert.Equal(new double[] { 17, 0, -3 }, Coordinates(moved, 4));
        var b = moved.GetProperty("nodes")[3];
        Assert.Equal("Manual", b.GetProperty("control").GetString());
        Assert.Equal(90, b.GetProperty("position").GetDouble());
        Assert.Equal(90, b.GetProperty("displacement").GetDouble());
        Assert.Equal("Base/XLinear/BManual/Tool", moved.GetProperty("nodes")[4].GetProperty("path").GetString());
        var matrix = b.GetProperty("worldMatrix").Deserialize<double[]>()!;
        double[] expected = [0, 0, 1, 17, 0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 0, 1];
        Assert.Equal(expected, matrix.Select(value => Math.Round(value, 12)));
    }

    [Theory]
    [InlineData("[]", "positions")]
    [InlineData("""{"X1":20,"X1":21}""", "Duplicate motion address 'X1'")]
    [InlineData("""{"Y":0}""", "Unknown motion address 'Y'")]
    [InlineData("""{"B":91}""", "outside [0, 90]")]
    [InlineData("""{"B":"90"}""", "finite number")]
    [InlineData("""{"B":1e400}""", "finite number")]
    public void RejectsInvalidPositions(string json, string context)
    {
        Assert.Contains(context, Assert.Throws<McpException>(() => Preview(json)).Message);
    }

    private static double[] Coordinates(JsonElement result, int index) =>
        result.GetProperty("nodes")[index].GetProperty("coordinatesMm").Deserialize<double[]>()!
            .Select(value => Math.Round(value, 12)).ToArray();

    private static JsonElement Preview(string? json = null)
    {
        var tree = new KinematicTree("Branched", "Swiss",
        [
            Node("Base", null, "base", [0, 0, 0]),
            Node("XLinear", "Base", "linear", [1, 0, 0], [1, 0, 0], "X1", 0, 30, 20, 10, "CNC"),
            Node("Fixed", "XLinear", "fixed", [0, 5, 0]),
            Node("BManual", "XLinear", "rotary", [2, 0, 0], [0, 1, 0], "B", 0, 90, 0, 0, "Manual"),
            Node("Tool", "BManual", "tool", [3, 0, 0])
        ]);
        using var positions = json is null ? null : JsonDocument.Parse(json);
        return JsonSerializer.SerializeToElement(KinematicPoses.Preview(tree, positions?.RootElement));
    }

    private static KinematicNode Node(
        string id, string? parent, string kind, double[] origin, double[]? direction = null,
        string? address = null, double min = 0, double max = 0, double home = 0, double design = 0,
        string control = "") =>
        new(id, parent, kind, origin, direction ?? [0, 0, 0], address, min, max, home, design,
            control, 1, 1, null);
}
