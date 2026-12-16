using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class RobotTcpTools
{
    [McpServerTool(Name = "calculate_native_robot_tcp", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Рассчитать локальную и визуальную матрицы TCP по встроенным правилам штатных шаблонов MM19. Без аргументов возвращает каталог и доступность профилей. Матрицы 4×4 по строкам, перенос в мм.")]
    public static string CalculateNativeRobotTcp(
        CancellationToken cancellationToken,
        [Description("Точный ID шаблона из каталога.")] string? template = null,
        [Description("X, Y, Z в мм в полях TCP MachineMaker.")] double[]? position = null,
        [Description("Значения полей TCP в порядке rotationFields и в единицах rotationUnits из каталога.")] double[]? rotation = null,
        [Description("Вылет инструмента в мм.")] double? toolLength = null,
        [Description("Ориентация инструмента из каталога. По умолчанию Default.")] string? toolOrientation = null,
        [Description("ID либо путь Schema/… для frameEdit в явном дереве. Родитель должен совпадать с владельцем TCP.")] string? nodeId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (nodeId != null) KinematicTcp.FrameId(nodeId);
        var job = new RobotTcpWorker.Job(template, position, rotation, toolLength, toolOrientation, nodeId);
        try { return RobotTcpWorker.Calculate(job); }
        catch (InvalidDataException ex) { throw new McpException(ex.Message); }
    }
}
