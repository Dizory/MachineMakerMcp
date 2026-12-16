using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public sealed record RobotBaseObservation(double[] RobotPoint, double[] WorldPoint);

public static partial class OsdTools
{
    [McpServerTool(Name = "fit_robot_base", ReadOnly = true, Idempotent = true),
     Description("Оценить поворот и неизвестное смещение базы по парам опорных точек с остатками в миллиметрах.")]
    public static string FitRobotBase(RobotBaseObservation[] observations) =>
        JsonSerializer.Serialize(KinematicRobotBaseCalibration.Fit(observations), JsonSerializerOptions.Web);
}

internal static partial class KinematicRobotBaseCalibration
{
    internal sealed record FitResult(string Schema, Frame Base, double[] WorldMatrix, double[][] ResidualsMm,
        double RmsMm, double MaxErrorMm);

    internal static FitResult Fit(RobotBaseObservation[] observations)
    {
        if (observations is not { Length: >= 3 and <= 4096 } || observations.Any(o => o == null ||
            !Valid(o.RobotPoint) || !Valid(o.WorldPoint)))
            throw Error("expected 3 to 4096 paired finite points in millimeters");

        var robot = observations.Select(o => o.RobotPoint).ToArray();
        var world = observations.Select(o => o.WorldPoint).ToArray();
        var a = Centroid(robot);
        var b = Centroid(world);
        CheckSpread(robot, a);
        CheckSpread(world, b);
        var covariance = new double[3, 3];
        for (int k = 0; k < robot.Length; k++)
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    covariance[i, j] += (robot[k][i] - a[i]) * (world[k][j] - b[j]);

        double xx = covariance[0, 0], xy = covariance[0, 1], xz = covariance[0, 2];
        double yx = covariance[1, 0], yy = covariance[1, 1], yz = covariance[1, 2];
        double zx = covariance[2, 0], zy = covariance[2, 1], zz = covariance[2, 2];
        // The largest eigenvector of Horn's symmetric matrix is the optimal rotation.
        double[,] horn =
        {
            { xx + yy + zz, yz - zy, zx - xz, xy - yx },
            { yz - zy, xx - yy - zz, xy + yx, zx + xz },
            { zx - xz, xy + yx, -xx + yy - zz, yz + zy },
            { xy - yx, zx + xz, yz + zy, -xx - yy + zz }
        };
        var q = LargestEigenvector(horn);
        double w = q[0], x = q[1], y = q[2], z = q[3];
        double[] matrix =
        [
            1 - 2 * (y * y + z * z), 2 * (x * y - w * z), 2 * (x * z + w * y), 0,
            2 * (x * y + w * z), 1 - 2 * (x * x + z * z), 2 * (y * z - w * x), 0,
            2 * (x * z - w * y), 2 * (y * z + w * x), 1 - 2 * (x * x + y * y), 0,
            0, 0, 0, 1
        ];
        double[] origin = Enumerable.Range(0, 3).Select(i => b[i] - Transform(a, i)).ToArray();
        for (int i = 0; i < 3; i++) matrix[i * 4 + 3] = origin[i];
        double[][] residualsMm = observations.Select(o => Enumerable.Range(0, 3)
            .Select(i => Transform(o.RobotPoint, i) - o.WorldPoint[i]).ToArray()).ToArray();
        var errors = residualsMm.Select(Length).ToArray();
        return new("mm.robot-base-fit/1", new Frame(origin, FixedXyzAngles(matrix)), matrix, residualsMm,
            Math.Sqrt(errors.Average(error => error * error)), errors.Max());

        double Transform(double[] point, int row) => matrix[row * 4] * point[0] +
            matrix[row * 4 + 1] * point[1] + matrix[row * 4 + 2] * point[2] + matrix[row * 4 + 3];

        static bool Valid(double[] point) => point is { Length: 3 } && point.All(n => float.IsFinite((float)n));
        static double[] Centroid(double[][] points) => Enumerable.Range(0, 3).Select(i => points.Average(p => p[i])).ToArray();
    }

    private static void CheckSpread(double[][] points, double[] centroid)
    {
        var offsets = points.Select(p => new[] { p[0] - centroid[0], p[1] - centroid[1], p[2] - centroid[2] }).ToArray();
        var longest = offsets.MaxBy(Length)!;
        double radius = Length(longest);
        if (radius == 0 || offsets.Max(offset => Length(Cross(offset, longest))) <= radius * radius * 1e-8)
            throw Error("point observations are collinear or too close to collinear");
    }

    private static double[] LargestEigenvector(double[,] matrix)
    {
        var vectors = new double[4, 4];
        for (int i = 0; i < 4; i++) vectors[i, i] = 1;
        double scale = matrix.Cast<double>().Max(Math.Abs);
        for (int iteration = 0; iteration < 64; iteration++)
        {
            int p = 0, q = 1;
            for (int i = 0; i < 4; i++)
                for (int j = i + 1; j < 4; j++)
                    if (Math.Abs(matrix[i, j]) > Math.Abs(matrix[p, q])) (p, q) = (i, j);
            if (Math.Abs(matrix[p, q]) <= scale * 1e-15) break;
            double angle = 0.5 * Math.Atan2(2 * matrix[p, q], matrix[q, q] - matrix[p, p]);
            var (s, c) = Math.SinCos(angle);
            for (int i = 0; i < 4; i++)
            {
                (matrix[i, p], matrix[i, q]) = (c * matrix[i, p] - s * matrix[i, q], s * matrix[i, p] + c * matrix[i, q]);
                (vectors[i, p], vectors[i, q]) = (c * vectors[i, p] - s * vectors[i, q], s * vectors[i, p] + c * vectors[i, q]);
            }
            for (int i = 0; i < 4; i++)
                (matrix[p, i], matrix[q, i]) = (c * matrix[p, i] - s * matrix[q, i], s * matrix[p, i] + c * matrix[q, i]);
        }
        var order = Enumerable.Range(0, 4).OrderByDescending(i => matrix[i, i]).ToArray();
        if (matrix[order[0], order[0]] - matrix[order[1], order[1]] <= scale * 1e-12)
            throw Error("the measurements do not identify a unique rotation");
        return Enumerable.Range(0, 4).Select(i => vectors[i, order[0]]).ToArray();
    }
}
