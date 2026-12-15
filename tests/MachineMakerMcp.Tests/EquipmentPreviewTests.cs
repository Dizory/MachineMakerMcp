using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class EquipmentPreviewTests
{
    private const string SourceSha256 = "ac60782147f4b4b27e1be7a6bc6e314e48aa7eae9cc99cdc0375f04d0a5dfd71";
    private const string Selector = "Schema/AxisY/AxisX/ConnectorBlock1/CNC320R_2_SelectorBlock";
    private const string DefaultBranch = "BaseMachineEquipment2";
    private const string Table = "Schema/AxisY/AxisX/SimpleWorkpieceWrapper0/Workpiece0";
    private const string RotaryTable = Selector + "/" + DefaultBranch + "/AxisA1/SimpleWorkpieceWrapper/Workpiece";
    private const double X = -580;
    private const double Y = -310;

    [Theory]
    [InlineData(0, 30, -527)]
    [InlineData(90, -40, -537)]
    [InlineData(-90, 40, -597)]
    public async Task MapsRotaryTablePointIntoBase(double aDeg, double expectedY, double expectedZ)
    {
        var source = Environment.GetEnvironmentVariable("MM_TEST_SINO_XML");
        if (string.IsNullOrEmpty(source)) return;

        JsonElement axes = JsonSerializer.SerializeToElement(new { xMm = X, yMm = Y, aDeg });
        using var response = JsonDocument.Parse(await EquipmentTools.PreviewMillingEquipment(
            source, SourceSha256, RotaryTable, [10, 30, 40], axes: axes));
        var result = response.RootElement;
        AssertPreview(result, DefaultBranch, RotaryTable);
        AssertVector(result.GetProperty("pointInBaseMm"), [450, expectedY, expectedZ]);
        var returnedAxes = result.GetProperty("axes");
        Assert.Equal(aDeg, returnedAxes.GetProperty("aDeg").GetDouble());

        var matrix = result.GetProperty("matrix");
        Assert.Equal(440, matrix[3].GetDouble(), precision: 9);
        Assert.Equal(0, matrix[7].GetDouble(), precision: 9);
        Assert.Equal(-567, matrix[11].GetDouble(), precision: 9);
    }

    [Fact]
    public async Task Base0ExposesOnlyTheFixedTable()
    {
        var source = Environment.GetEnvironmentVariable("MM_TEST_SINO_XML");
        if (string.IsNullOrEmpty(source)) return;

        using var inspection = JsonDocument.Parse(await EquipmentTools.InspectMillingEquipment(source, SourceSha256));
        var branches = inspection.RootElement.GetProperty("branches");
        Assert.Equal(2, branches.GetArrayLength());
        var base0 = Assert.Single(branches.EnumerateArray(), branch => branch.GetProperty("id").GetString() == "Base0");
        Assert.Equal(Selector + "/Base0", base0.GetProperty("path").GetString());
        Assert.Equal(Table, Assert.Single(base0.GetProperty("outputPaths").EnumerateArray()).GetString());
        var defaultBranch = Assert.Single(branches.EnumerateArray(),
            branch => branch.GetProperty("id").GetString() == DefaultBranch);
        Assert.Equal(Selector + "/" + DefaultBranch, defaultBranch.GetProperty("path").GetString());
        Assert.Equal(new[] { Table, RotaryTable },
            defaultBranch.GetProperty("outputPaths").EnumerateArray().Select(output => output.GetString()));

        JsonElement axes = JsonSerializer.SerializeToElement(new { xMm = X, yMm = Y });
        using var response = JsonDocument.Parse(await EquipmentTools.PreviewMillingEquipment(
            source, SourceSha256, Table, [10, 30, 40], activeNode: "Base0", axes: axes));
        var result = response.RootElement;
        AssertPreview(result, "Base0", Table);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("axes").GetProperty("aDeg").ValueKind);
        AssertVector(result.GetProperty("pointInBaseMm"), [10, 30, -737]);
    }

    [Theory]
    [InlineData("Workpiece", null, "{}", "EQUIPMENT_OUTPUT_PATH")]
    [InlineData(RotaryTable, "Base0", "{}", "EQUIPMENT_OUTPUT_INACTIVE")]
    [InlineData(Table, "Base0", "{\"aDeg\":0}", "EQUIPMENT_AXIS_INACTIVE")]
    [InlineData(Table, "base0", "{}", "EQUIPMENT_BRANCH")]
    [InlineData(Table, null, "{\"xMm\":-1161}", "EQUIPMENT_AXIS_RANGE")]
    [InlineData(Table, null, "{\"xMm\":1}", "EQUIPMENT_AXIS_RANGE")]
    [InlineData(Table, null, "{\"yMm\":-621}", "EQUIPMENT_AXIS_RANGE")]
    [InlineData(Table, null, "{\"yMm\":1}", "EQUIPMENT_AXIS_RANGE")]
    public async Task RejectsInvalidOutputBranchOrAxes(string outputPath, string? activeNode, string axesJson, string code)
    {
        var source = Environment.GetEnvironmentVariable("MM_TEST_SINO_XML");
        if (string.IsNullOrEmpty(source)) return;

        using var axes = JsonDocument.Parse(axesJson);
        var exception = await Assert.ThrowsAsync<McpException>(() => EquipmentTools.PreviewMillingEquipment(
            source, SourceSha256, outputPath, [10, 30, 40], activeNode, axes.RootElement));
        Assert.Equal(code, exception.Message);
    }

    private static void AssertPreview(JsonElement result, string activeNode, string outputPath)
    {
        Assert.Equal("mm.milling-equipment-preview/1", result.GetProperty("schema").GetString());
        Assert.Equal("Base", result.GetProperty("frame").GetString());
        Assert.Equal(activeNode, result.GetProperty("activeNode").GetString());
        Assert.Equal(outputPath, result.GetProperty("outputPath").GetString());
        Assert.False(result.GetProperty("camVerified").GetBoolean());
        Assert.Equal(16, result.GetProperty("matrix").GetArrayLength());

        var axes = result.GetProperty("axes");
        Assert.Equal(X, axes.GetProperty("xMm").GetDouble());
        Assert.Equal(Y, axes.GetProperty("yMm").GetDouble());
    }

    private static void AssertVector(JsonElement actual, double[] expected)
    {
        Assert.Equal(expected.Length, actual.GetArrayLength());
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], actual[i].GetDouble(), precision: 9);
    }
}
