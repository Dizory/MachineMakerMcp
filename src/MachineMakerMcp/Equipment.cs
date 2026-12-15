using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed record EquipmentOutput(string Path, string Caption, string AxisId, double[] WrapperMatrix);
internal sealed record LinearAxis(double Initial, double Min, double Max, double Factor);

internal sealed record Equipment(string SelectorPath, string Module, string Empty,
    EquipmentOutput Table, EquipmentOutput Rotary, double[] ConnectorMatrix, double[] TransformDataMatrix,
    double[] AxisMatrix, double AxisScale, LinearAxis? X, LinearAxis? Y)
{
    internal string Preview(string sourceSha256, string outputPath, double[] pointMm,
        string? activeNode, JsonElement? axes)
    {
        if (X is null || Y is null) throw new McpException("EQUIPMENT_PREVIEW_UNSUPPORTED");
        activeNode ??= Module;
        if (activeNode != Module && activeNode != Empty) throw new McpException("EQUIPMENT_BRANCH");
        bool rotary = outputPath == Rotary.Path;
        if (!rotary && outputPath != Table.Path) throw new McpException("EQUIPMENT_OUTPUT_PATH");
        if (rotary && activeNode == Empty) throw new McpException("EQUIPMENT_OUTPUT_INACTIVE");
        if (pointMm is not { Length: 3 } || !pointMm.All(double.IsFinite))
            throw new McpException("EQUIPMENT_POINT");

        var (xMm, yMm, aDeg) = ReadAxes(axes, X, Y, activeNode == Module);
        var slide = EquipmentTools.Shift(xMm * X.Factor, yMm * Y.Factor, 0);
        // The pinned selector maps its base via T0. Applying TransformData again would double the shift.
        var matrix = rotary
            ? Compose(slide, ConnectorMatrix, TransformDataMatrix, AxisMatrix,
                RotateZ(aDeg!.Value * AxisScale), Rotary.WrapperMatrix)
            : Compose(slide, Table.WrapperMatrix);
        var pointInBaseMm = new double[3];
        for (int i = 0; i < 3; i++)
        {
            int row = i * 4;
            pointInBaseMm[i] = matrix[row] * pointMm[0] + matrix[row + 1] * pointMm[1] +
                matrix[row + 2] * pointMm[2] + matrix[row + 3];
            if (!double.IsFinite(pointInBaseMm[i])) throw new McpException("EQUIPMENT_POINT");
        }
        return JsonSerializer.Serialize(new
        {
            schema = "mm.milling-equipment-preview/1", sourceSha256, frame = "Base", units = "mm",
            activeNode, outputPath, axes = new { xMm, yMm, aDeg }, matrix, pointMm, pointInBaseMm,
            machineCoreRun = false, camVerified = false, motionChecked = false, chChecked = false
        });
    }

    private static (double, double, double?) ReadAxes(JsonElement? axes, LinearAxis x, LinearAxis y, bool attached)
    {
        double xMm = x.Initial, yMm = y.Initial;
        double? aDeg = attached ? 0 : null;
        if (axes is null) return (xMm, yMm, aDeg);
        const string invalid = "EQUIPMENT_AXES";
        if (axes.Value.ValueKind != JsonValueKind.Object) throw new McpException(invalid);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in axes.Value.EnumerateObject())
        {
            if (!seen.Add(field.Name) || field.Value.ValueKind != JsonValueKind.Number ||
                !field.Value.TryGetDouble(out var value) || !double.IsFinite(value) ||
                !JsonElement.DeepEquals(field.Value, JsonSerializer.SerializeToElement(value)))
                throw new McpException(invalid);
            switch (field.Name)
            {
                case "xMm": xMm = value; break;
                case "yMm": yMm = value; break;
                case "aDeg" when !attached: throw new McpException("EQUIPMENT_AXIS_INACTIVE");
                case "aDeg": aDeg = value; break;
                default: throw new McpException(invalid);
            }
        }
        if (xMm < x.Min || xMm > x.Max || yMm < y.Min || yMm > y.Max)
            throw new McpException("EQUIPMENT_AXIS_RANGE");
        return (xMm, yMm, aDeg);
    }

    private static double[] RotateZ(double degrees)
    {
        var (s, c) = double.SinCosPi((degrees % 360) / 180);
        return [c,-s,0,0, s,c,0,0, 0,0,1,0, 0,0,0,1];
    }

    private static double[] Compose(params double[][] matrices)
    {
        var left = matrices[0];
        foreach (var right in matrices.AsSpan(1))
        {
            var product = new double[16];
            for (int row = 0; row < 16; row += 4)
                for (int col = 0; col < 4; col++)
                    for (int k = 0; k < 4; k++)
                        product[row + col] += left[row + k] * right[k * 4 + col];
            left = product;
        }
        return left;
    }
}
