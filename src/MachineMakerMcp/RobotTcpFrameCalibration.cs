using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class RobotTcpFrameCalibrationTools
{
    [McpServerTool(Name = "calibrate_robot_tcp_frame", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Определить положение TCP по касаниям и ориентацию по измерениям направлений +X и +Y инструмента.")]
    public static string CalibrateRobotTcpFrame(
        [Description("Не менее трёх матриц фланца при касании общей точки, как в calibrate_robot_tcp.")] JsonElement flangePoses,
        [Description("Массив {flangePose,xDirection?,yDirection?}. Направления выражены в базисе позы фланца " +
            "со стороны положительных осей инструмента. Нужен хотя бы один замер каждой оси.")] JsonElement directions,
        [Description("ID либо путь Schema/… к узлу TCP с родителем в системе фланца.")] string? nodeId = null) =>
        JsonSerializer.Serialize(KinematicTcp.CalibrateFrame(flangePoses, directions, nodeId), JsonSerializerOptions.Web);
}

internal static partial class KinematicTcp
{
    internal static object CalibrateFrame(JsonElement flangePoses, JsonElement directions, string? nodeId)
    {
        if (directions.ValueKind != JsonValueKind.Array)
            throw Error("directions requires an array");
        var xSamples = new List<double[]>();
        var ySamples = new List<double[]>();
        foreach (var sample in directions.EnumerateArray())
        {
            var fields = KinematicTree.Fields(sample, "directions", "flangePose", "xDirection", "yDirection");
            var flange = Vector(fields["flangePose"], "directions.flangePose", 16);
            if (!AssemblyTools.IsRigid(flange, 1e-6))
                throw Error("directions.flangePose must be a proper rigid transformation");
            var xInput = fields["xDirection"];
            var yInput = fields["yDirection"];
            if (xInput.ValueKind == JsonValueKind.Undefined && yInput.ValueKind == JsonValueKind.Undefined)
                throw Error("each observation requires at least one signed direction");
            if (xInput.ValueKind != JsonValueKind.Undefined) xSamples.Add(ToFlange(xInput, "xDirection", flange));
            if (yInput.ValueKind != JsonValueKind.Undefined) ySamples.Add(ToFlange(yInput, "yDirection", flange));
        }

        var x = MeanDirection(xSamples, "xDirection");
        var measuredY = MeanDirection(ySamples, "yDirection");
        var z = UnitDirection(CrossDirections(x, measuredY), "mean tool directions are nearly collinear", 1e-8);
        var y = CrossDirections(z, x);
        var pivot = JsonSerializer.SerializeToElement(Calibrate(flangePoses, null, null), JsonSerializerOptions.Web);
        var position = Vector(pivot.GetProperty("tcpInFlangeMm"), "tcpInFlangeMm", 3);
        double[] measuredFrame =
        [
            x[0], y[0], z[0], position[0],
            x[1], y[1], z[1], position[1],
            x[2], y[2], z[2], position[2],
            0, 0, 0, 1
        ];
        return new
        {
            schema = "mm.robot-tcp-frame-calibration/1", measuredFrame,
            pivotQuality = pivot.GetProperty("quality"),
            directionResidualsDegrees = new
            {
                x = xSamples.Select(sample => AngularResidual(sample, x)).ToArray(),
                y = ySamples.Select(sample => AngularResidual(sample, y)).ToArray()
            },
            frameEdit = FrameEdit(nodeId, measuredFrame)
        };
    }

    private static double[] ToFlange(JsonElement input, string name, double[] flange)
    {
        var world = UnitDirection(Vector(input, name, 3), name + " requires a nonzero direction");
        return UnitDirection(Enumerable.Range(0, 3).Select(i =>
            flange[i] * world[0] + flange[4 + i] * world[1] + flange[8 + i] * world[2]).ToArray(),
            name + " does not define a direction in flange coordinates");
    }

    private static double[] MeanDirection(List<double[]> samples, string name)
    {
        if (samples.Count == 0) throw Error("missing observations for " + name);
        var mean = Enumerable.Range(0, 3).Select(i => samples.Average(sample => sample[i])).ToArray();
        return UnitDirection(mean, name + " observations cancel", 1e-8);
    }

    private static double[] UnitDirection(double[] direction, string error, double minLength = 0)
    {
        double length = double.Hypot(double.Hypot(direction[0], direction[1]), direction[2]);
        if (length <= minLength) throw Error(error);
        return direction.Select(value => value / length).ToArray();
    }

    private static double[] CrossDirections(double[] a, double[] b) =>
        [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];

    private static double AngularResidual(double[] sample, double[] fitted)
    {
        var cross = CrossDirections(sample, fitted);
        double sine = double.Hypot(double.Hypot(cross[0], cross[1]), cross[2]);
        double cosine = sample[0] * fitted[0] + sample[1] * fitted[1] + sample[2] * fitted[2];
        return Math.Atan2(sine, cosine) * Degrees;
    }
}
