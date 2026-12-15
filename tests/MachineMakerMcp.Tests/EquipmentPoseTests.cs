using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class EquipmentPoseTests
{
    private const string SourceSha256 = "ac60782147f4b4b27e1be7a6bc6e314e48aa7eae9cc99cdc0375f04d0a5dfd71";
    private const string Selector = "Schema/AxisY/AxisX/ConnectorBlock1/CNC320R_2_SelectorBlock";
    private const string Module = "BaseMachineEquipment2";
    private const string Base0 = "Base0";
    private const string Table = "Schema/AxisY/AxisX/SimpleWorkpieceWrapper0/Workpiece0";
    private const string Rotary = Selector + "/" + Module + "/AxisA1/SimpleWorkpieceWrapper/Workpiece";

    // Row-major matrices from the SINO contract, independent of the XML reader.
    private static readonly Equipment Sino = new(Selector, Module, Base0,
        new(Table, "Workpiece", "AxisX", [1, 0, 0, -580, 0, 1, 0, -310, 0, 0, 1, -777, 0, 0, 0, 1]),
        new(Rotary, "Workpiece", "AxisA1", [0, 0, 1, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 0, 1]),
        [1, 0, 0, -100, 0, 1, 0, 100, 0, 0, 1, 0, 0, 0, 0, 1],
        [1, 0, 0, -40, 0, 1, 0, -410, 0, 0, 1, -567, 0, 0, 0, 1],
        [0, 0, -1, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1],
        -1, new(-580, -1160, 0, -1), new(-310, -620, 0, -1));

    [Theory]
    [InlineData(Module)]
    [InlineData(Base0)]
    public void MapsFixedTableAtShiftedAxes(string branch)
    {
        JsonElement axes = branch == Base0
            ? JsonSerializer.SerializeToElement(new { xMm = -500, yMm = -200 })
            : JsonSerializer.SerializeToElement(new { xMm = -500, yMm = -200, aDeg = 37 });
        using var response = JsonDocument.Parse(Sino.Preview(SourceSha256, Table, [10, 30, 40], branch, axes));
        var result = response.RootElement;

        AssertStaticPose(result, branch);
        AssertVector(result.GetProperty("matrix"), [1, 0, 0, -80, 0, 1, 0, -110, 0, 0, 1, -777, 0, 0, 0, 1]);
        AssertVector(result.GetProperty("pointInBaseMm"), [-70, -80, -737]);
        var angle = result.GetProperty("axes").GetProperty("aDeg");
        if (branch == Base0)
            Assert.Equal(JsonValueKind.Null, angle.ValueKind);
        else
            Assert.Equal(37, angle.GetDouble());
    }

    [Fact]
    public void MapsRotaryTableAtShiftedAxesAnd37Degrees()
    {
        JsonElement axes = JsonSerializer.SerializeToElement(new { xMm = -500, yMm = -200, aDeg = 37 });
        using var response = JsonDocument.Parse(Sino.Preview(SourceSha256, Rotary, [10, 30, 40], null, axes));
        var result = response.RootElement;

        AssertStaticPose(result, Module);
        const double cos37 = 0.7986355100472928;
        const double sin37 = 0.6018150231520483;
        AssertVector(result.GetProperty("matrix"),
            [1, 0, 0, 360, 0, cos37, -sin37, -110, 0, sin37, cos37, -567, 0, 0, 0, 1]);
        AssertVector(result.GetProperty("pointInBaseMm"), [370, -110.11353562466314, -517.0001289035469]);
    }

    [Theory]
    [InlineData(Rotary, "{\"xMm\":-500,\"yMm\":-200}", "EQUIPMENT_OUTPUT_INACTIVE")]
    [InlineData(Table, "{\"xMm\":-500,\"yMm\":-200,\"aDeg\":37}", "EQUIPMENT_AXIS_INACTIVE")]
    public void RejectsRotaryOutputAndAngleOnBase0(string output, string axesJson, string code)
    {
        using var axes = JsonDocument.Parse(axesJson);
        var error = Assert.Throws<McpException>(() =>
            Sino.Preview(SourceSha256, output, [10, 30, 40], Base0, axes.RootElement));
        Assert.Equal(code, error.Message);
    }

    private static void AssertStaticPose(JsonElement result, string branch)
    {
        Assert.Equal("Base", result.GetProperty("frame").GetString());
        Assert.Equal(branch, result.GetProperty("activeNode").GetString());
        Assert.False(result.GetProperty("motionChecked").GetBoolean());
        Assert.False(result.GetProperty("camVerified").GetBoolean());
    }

    private static void AssertVector(JsonElement actual, double[] expected)
    {
        Assert.Equal(expected.Length, actual.GetArrayLength());
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], actual[i].GetDouble(), precision: 9);
    }
}
