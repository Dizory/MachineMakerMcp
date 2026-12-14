using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class SwissTools
{
    private sealed record Setup(double InitialDeg, double DesignDeg, double[] CenterInX1Mm, double ThicknessMm);
    private static readonly JsonSerializerOptions Input = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    [McpServerTool(Name = "preview_swiss_manual_b", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Статический расчёт для контрольной схемы Swiss Type A (X2 - Y). №7 закреплён на X1, " +
        "№11 поворачивается вместе с ручной B. Возвращает матрицы 4 × 4 по строкам в X1, в том числе " +
        "прогноз встречного гнезда. Не создаёт станок и не проверяет движение в CAM.")]
    public static string PreviewSwissManualB(
        [Description("Обязательны initialDeg и designDeg от 0 до 90 градусов, centerInX1Mm — три координаты " +
            "центра B в X1, thicknessMm — положительная толщина осевого блока в мм. " +
            "Исходные точки гнёзд №7 и №11 в их блоках фиксированы по примеру MM-05.")]
        JsonElement setup)
    {
        if (setup.ValueKind != JsonValueKind.Object) throw new McpException("SWISS_B_FORMAT");
        Setup p;
        try { p = setup.Deserialize<Setup>(Input) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException("SWISS_B_FORMAT"); }
        if (p.CenterInX1Mm.Length != 3) throw new McpException("SWISS_B_FORMAT");
        if (!(p.InitialDeg is >= 0 and <= 90 && p.DesignDeg is >= 0 and <= 90)
            || !p.CenterInX1Mm.All(double.IsFinite) || !double.IsFinite(p.ThicknessMm) || p.ThicknessMm <= 0)
            throw new McpException("SWISS_B_RANGE");

        double x = p.CenterInX1Mm[0], y = p.CenterInX1Mm[1], z = p.CenterInX1Mm[2];
        double effectiveDeg = p.InitialDeg - p.DesignDeg;
        var (s, c) = double.SinCosPi(effectiveDeg / 180);
        // Positions of existing geometry already expressed in X1 at zero effective angle.
        // T(center) * Rx(initial - design) * T(-center), with 1 - cos stable near zero.
        double half = double.SinPi(effectiveDeg / 360);
        double oneMinusCos = c > 0.5 ? 2 * half * half : 1 - c;
        double[] fixedTransform = [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1];
        double[] rotatingTransform =
        [
            1, 0,  0, 0,
            0, c, -s, oneMinusCos * y + s * z,
            0, s,  c, oneMinusCos * z - s * y,
            0, 0,  0, 1
        ];

        // MM-05 local node frames, not transforms to apply again to already placed geometry.
        double[] axisB = [0,0,1,x, s,c,0,y, -c,s,0,z, 0,0,0,1];
        double[] lathe7 = [0,0,1,3, -1,0,0,-1, 0,-1,0,-2, 0,0,0,1];
        double[] axial11 = [0,-1,0,x-2, -c,0,s,y-c+3*s, -s,0,-c,z-s-3*c, 0,0,0,1];

        // MM-08 prediction only. The opposite socket is offset along the main socket's +Z.
        double[] predictedCounter11 = new double[16];
        for (int i = 0; i < 12; i += 4)
        {
            predictedCounter11[i] = axial11[i + 1];
            predictedCounter11[i + 1] = axial11[i];
            predictedCounter11[i + 2] = -axial11[i + 2];
            predictedCounter11[i + 3] = axial11[i + 3] + p.ThicknessMm * axial11[i + 2];
        }
        predictedCounter11[15] = 1;
        if (!rotatingTransform.All(double.IsFinite) || !predictedCounter11.All(double.IsFinite))
            throw new McpException("SWISS_B_RANGE");

        return JsonSerializer.Serialize(new
        {
            schema = "mm.swiss-manual-b/1", template = "Type A (X2 - Y)", frame = "X1", units = "mm",
            effectiveDeg, axisB, lathe7, axial11, predictedCounter11, fixedTransform, rotatingTransform,
            camVerified = false, motionChecked = false, chChecked = false
        });
    }
}
