using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "solve_kinematic_pose", ReadOnly = true, Idempotent = true),
     Description("Численно подобрать команды непрерывных независимых осей для точки и/или ориентации узла. " +
        "Если указан referenceNodeId, цель задана в подвижной системе этого узла. Результат проверяется прямым ходом.")]
    public static string SolveKinematicPose(
        [Description(TreeContract)] JsonElement definition,
        [Description("ID искомого узла.")] string nodeId,
        [Description("Адреса изменяемых независимых осей. Пустой массив проверяет заданную позу.")] string[] axes,
        [Description("Координаты цели [x,y,z] в мм.")] double[]? targetPoint = null,
        [Description("Ориентация цели [rx,ry,rz] в градусах, Rz*Ry*Rx.")] double[]? targetRotation = null,
        [Description("ID опорного узла. Без него цель в мировой системе.")] string? referenceNodeId = null,
        [Description("Точка [x,y,z] в локальной системе искомого узла. По умолчанию начало узла.")] double[]? localPoint = null,
        [Description("Начальные команды изменяемых осей и фиксированные команды остальных. Пропущенные берутся из home.")]
        JsonElement? positions = null,
        double positionToleranceMm = 0.001,
        double angleToleranceDeg = 0.01,
        int maxIterations = 100,
        CancellationToken cancellationToken = default)
    {
        var tree = KinematicTree.ForPreview(definition);
        var result = KinematicSolve.Run(tree, nodeId, axes, targetPoint, targetRotation, referenceNodeId,
            localPoint, positions, positionToleranceMm, angleToleranceDeg, maxIterations, cancellationToken);
        return JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
    }
}
