using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public sealed record RobotTcpPointObservation(double[] FlangePose, double[] ToolPoint, double[] WorldPoint);

public static partial class OsdTools
{
    [McpServerTool(Name = "fit_robot_tcp_from_points", ReadOnly = true, Idempotent = true),
     Description("Определить позу TCP по измеренным в мире точкам оснастки с известными локальными координатами.")]
    public static string FitRobotTcpFromPoints(
        [Description("Пары координат одной точки в оснастке и в мире с матрицей фланца в момент замера.")]
        RobotTcpPointObservation[] observations, string? nodeId = null) =>
        JsonSerializer.Serialize(KinematicTcp.FitFromPoints(observations, nodeId), JsonSerializerOptions.Web);
}

internal static partial class KinematicTcp
{
    internal static object FitFromPoints(RobotTcpPointObservation[] observations, string? nodeId)
    {
        if (observations is not { Length: >= 3 and <= 4096 })
            throw Error("expected 3 to 4096 point observations");
        var pairs = new RobotBaseObservation[observations.Length];
        for (int i = 0; i < observations.Length; i++)
        {
            var observation = observations[i];
            if (observation?.FlangePose is not { Length: 16 } flange ||
                flange.Any(value => !float.IsFinite((float)value)) ||
                !AssemblyTools.IsRigid(flange, 1e-6) ||
                observation.WorldPoint is not { Length: 3 } world ||
                world.Any(value => !float.IsFinite((float)value)))
                throw Error("each observation requires a rigid flange pose and a finite world point");
            double x = world[0] - flange[3], y = world[1] - flange[7], z = world[2] - flange[11];
            double[] flangePoint =
            [
                flange[0] * x + flange[4] * y + flange[8] * z,
                flange[1] * x + flange[5] * y + flange[9] * z,
                flange[2] * x + flange[6] * y + flange[10] * z
            ];
            pairs[i] = new(observation.ToolPoint, flangePoint);
        }
        var fit = KinematicRobotBaseCalibration.Fit(pairs);
        return new
        {
            schema = "mm.robot-tcp-point-fit/1", measuredFrame = fit.WorldMatrix,
            residualsInFlangeMm = fit.ResidualsMm, fit.RmsMm, fit.MaxErrorMm,
            frameEdit = FrameEdit(nodeId, fit.WorldMatrix)
        };
    }
}
