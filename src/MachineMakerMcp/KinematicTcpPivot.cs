using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "calibrate_robot_tcp", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Оценить позицию TCP по касаниям общей неподвижной точки и вернуть остатки подгонки. " +
        "Ориентация инструмента методом касаний не определяется.")]
    public static string CalibrateRobotTcp(
        [Description("Не менее трёх поз фланца в одном базисе. Каждая поза — массив из 16 чисел " +
            "по строкам, преобразует координаты из системы фланца в базовую, перенос в мм.")] JsonElement flangePoses,
        [Description("ID шаблона для подготовки tcp.calibration. Базис фланца должен совпадать с базисом владельца TCP.")] string? template = null,
        [Description("Независимо заданная ориентация в формате r11…r33 для calculate_robot_tcp, " +
            "массив из 9 чисел по строкам. Передаётся вместе с template.")] JsonElement? calibrationRotation = null) =>
        JsonSerializer.Serialize(KinematicTcp.Calibrate(flangePoses, template, calibrationRotation), JsonSerializerOptions.Web);
}

internal static partial class KinematicTcp
{
    private const double MaxPivotCondition = 1e8;
    private const double MinimumPivotGain = 1e-6;

    internal static object Calibrate(JsonElement flangePoses, string? template, JsonElement? calibrationRotation)
    {
        if (flangePoses.ValueKind != JsonValueKind.Array || flangePoses.GetArrayLength() < 3)
            throw Error("flangePoses requires at least three poses");
        if ((template != null) != calibrationRotation.HasValue)
            throw Error("template and calibrationRotation must be supplied together");

        var poses = new double[flangePoses.GetArrayLength()][];
        var mean = new double[12];
        int index = 0;
        foreach (var sample in flangePoses.EnumerateArray())
        {
            var pose = Vector(sample, $"flangePoses[{index}]", 16);
            if (!AssemblyTools.IsRigid(pose, 1e-6))
                throw Error($"flangePoses[{index}] must be a proper rigid transformation");
            if (!float.IsFinite((float)pose[3]) || !float.IsFinite((float)pose[7]) || !float.IsFinite((float)pose[11]))
                throw Error($"flangePoses[{index}] position exceeds the MachineCore range");
            poses[index++] = pose;
            for (int j = 0; j < mean.Length; j++)
                mean[j] += (pose[j] - poses[0][j]) / poses.Length;
        }

        // Center R*p + t = c to eliminate the common point c. Stream the three
        // equations per pose through QR so the solve does not square the condition number.
        var upper = new double[3, 4];
        Span<double> row = stackalloc double[4];
        foreach (var pose in poses)
            for (int offset = 0; offset < 12; offset += 4)
            {
                for (int j = 0; j < 4; j++)
                    row[j] = (pose[offset + j] - poses[0][offset + j]) - mean[offset + j];
                row[3] = -row[3];
                AddPivotEquation(upper, row);
            }

        var (condition, inverseNorm) = PivotCondition(upper);
        double normalizedGain = 1 / (inverseNorm * Math.Sqrt(poses.Length));
        if (condition > MaxPivotCondition || normalizedGain < MinimumPivotGain)
            throw Error("flange orientations do not determine the TCP position reliably; use poses tilted about different axes");

        var tcpInFlangeMm = SolvePivot(upper, [upper[0, 3], upper[1, 3], upper[2, 3]]);
        var fixedPointInBaseMm = new double[3];
        for (int axis = 0; axis < 3; axis++)
        {
            int offset = 4 * axis;
            double coordinate = poses[0][offset + 3] + mean[offset + 3];
            for (int j = 0; j < 3; j++)
                coordinate += (poses[0][offset + j] + mean[offset + j]) * tcpInFlangeMm[j];
            fixedPointInBaseMm[axis] = coordinate;
        }

        var residualsMm = new double[poses.Length];
        double sumSquares = 0;
        for (int i = 0; i < poses.Length; i++)
        {
            double distance = 0;
            for (int offset = 0; offset < 12; offset += 4)
            {
                double residual = poses[i][offset + 3] - poses[0][offset + 3] - mean[offset + 3];
                for (int j = 0; j < 3; j++)
                    residual += (poses[i][offset + j] - poses[0][offset + j] - mean[offset + j]) * tcpInFlangeMm[j];
                distance = double.Hypot(distance, residual);
            }
            residualsMm[i] = distance;
            sumSquares += distance * distance;
        }

        return new
        {
            schema = "mm.robot-tcp-pivot/1", tcpInFlangeMm, fixedPointInBaseMm,
            orientationDetermined = false, template,
            tcp = template == null ? null : PivotCalibration(template, calibrationRotation!.Value, tcpInFlangeMm),
            quality = new
            {
                sampleCount = poses.Length, rmsMm = Math.Sqrt(sumSquares / poses.Length),
                maxMm = residualsMm.Max(), residualsMm, qrConditionInfinity = condition, normalizedGain
            }
        };
    }

    private static void AddPivotEquation(double[,] upper, Span<double> row)
    {
        for (int column = 0; column < 3; column++)
        {
            double diagonal = upper[column, column];
            double norm = double.Hypot(diagonal, row[column]);
            if (norm == 0) continue;
            double cosine = diagonal / norm;
            double sine = row[column] / norm;
            upper[column, column] = norm;
            for (int j = column + 1; j < 4; j++)
            {
                double previous = upper[column, j];
                upper[column, j] = cosine * previous + sine * row[j];
                row[j] = cosine * row[j] - sine * previous;
            }
        }
    }

    private static double[] SolvePivot(double[,] upper, double[] rhs)
    {
        for (int i = 2; i >= 0; i--)
        {
            for (int j = i + 1; j < 3; j++) rhs[i] -= upper[i, j] * rhs[j];
            rhs[i] /= upper[i, i];
        }
        return rhs;
    }

    private static (double Condition, double InverseNorm) PivotCondition(double[,] upper)
    {
        var inverseRowSums = new double[3];
        double norm = 0;
        for (int i = 0; i < 3; i++)
        {
            if (upper[i, i] < 1e-12) return (double.PositiveInfinity, double.PositiveInfinity);
            norm = Math.Max(norm, Enumerable.Range(i, 3 - i).Sum(j => Math.Abs(upper[i, j])));
            var unit = new double[3];
            unit[i] = 1;
            var inverseColumn = SolvePivot(upper, unit);
            for (int j = 0; j < 3; j++) inverseRowSums[j] += Math.Abs(inverseColumn[j]);
        }
        double inverseNorm = inverseRowSums.Max();
        return (norm * inverseNorm, inverseNorm);
    }

    private static object PivotCalibration(string template, JsonElement rotation, double[] position)
    {
        var profile = Profiles.SingleOrDefault(item => item.Template == template) ?? throw Error("unsupported template " + template);
        var components = Vector(rotation, "calibrationRotation", 9);
        var fields = new Dictionary<string, object> { ["calibrationType"] = "TCP" };
        (fields["dx"], fields["dy"], fields["dz"]) = profile.Brand switch
        {
            "Kuka" => (-position[1], -position[0], -position[2]),
            "Fanuc" => (position[1], position[0], -position[2]),
            _ => (position[0], position[1], position[2])
        };
        for (int i = 0; i < CalibrationMatrixKeys.Length; i++)
            fields[CalibrationMatrixKeys[i]] = components[i];
        var tcp = JsonSerializer.SerializeToElement(new { calibration = fields });
        Calculate(template, tcp, null);
        return tcp;
    }
}
