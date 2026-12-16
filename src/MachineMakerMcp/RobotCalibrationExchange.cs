using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class RobotCalibrationExchange
{
    private static readonly string[] MatrixFields =
    [
        "r11", "r12", "r13", "dx", "r21", "r22", "r23", "dy", "r31", "r32", "r33", "dz"
    ];

    [McpServerTool(Name = "convert_robot_calibration_result", ReadOnly = true, Idempotent = true),
     Description("Читает или собирает поля результата калибровки MM19 TCP/FRAME. Матрица записана по строкам в исходной системе результата. Операция локальная.")]
    public static string ConvertResult(
        [Description("Объект MM19 с calibrationType (0 TCP, 1 FRAME), dx/dy/dz и r11…r33.")] JsonElement? result = null,
        [Description("Матрица 4×4 по строкам в соглашении исходного результата калибровки.")] double[]? matrix = null,
        [Description("TCP или FRAME при формировании объекта результата.")] string? calibrationType = null)
    {
        static McpException Error(string detail) => new("ROBOT_CALIBRATION_RESULT_INVALID: " + detail);
        if (result.HasValue == (matrix != null) || result.HasValue && calibrationType != null)
            throw Error("provide either result or matrix with calibrationType");

        int type;
        if (result is { } source)
        {
            if (source.ValueKind != JsonValueKind.Object)
                throw Error("expected an object");
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var field in source.EnumerateObject())
                if (!fields.TryAdd(field.Name, field.Value))
                    throw Error("duplicate " + field.Name);
            if (!fields.TryGetValue("calibrationType", out var value) || value.ValueKind != JsonValueKind.Number ||
                !value.TryGetInt32(out type) || type is not (0 or 1))
                throw Error("calibrationType must be 0 (TCP) or 1 (FRAME)");
            matrix = new double[16];
            matrix[15] = 1;
            for (int i = 0; i < MatrixFields.Length; i++)
            {
                string key = MatrixFields[i];
                if (!fields.TryGetValue(key, out value) || value.ValueKind != JsonValueKind.Number ||
                    !value.TryGetDouble(out matrix[i]))
                    throw Error("missing or invalid " + key);
            }
        }
        else
        {
            type = calibrationType switch { "TCP" => 0, "FRAME" => 1, _ => throw Error("expected TCP or FRAME") };
        }

        if (matrix is not { Length: 16 } || matrix.Any(value => !double.IsFinite(value)) || !AssemblyTools.IsRigid(matrix))
            throw Error("expected a proper rigid transformation");
        var payload = new Dictionary<string, object> { ["calibrationType"] = type };
        for (int i = 0; i < MatrixFields.Length; i++) payload.Add(MatrixFields[i], matrix[i]);
        return JsonSerializer.Serialize(new
        {
            schema = "mm.robot-calibration-result/1",
            calibrationType = type == 0 ? "TCP" : "FRAME",
            matrix, result = payload
        }, JsonSerializerOptions.Web);
    }
}
