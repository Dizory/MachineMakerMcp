using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class SwissTools
{
    internal sealed record HolderPoints(string Frame, string Units, double[] Lathe7, double[] Axial11);
    private const string HolderFormat = "SWISS_HOLDER_FORMAT";
    private const string HolderRange = "SWISS_HOLDER_RANGE";

    [McpServerTool(Name = "localize_swiss_holders", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Перевести точки крепления №7 и №11 из X1 в системы их блоков для Swiss Type A (X2 - Y). " +
        "Отдельно показать результат округления координат держателей при записи XML и отклонения в X1. " +
        "Не создаёт файлы и не назначает допуск.")]
    public static string LocalizeSwissHolders(
        [Description("initialDeg и designDeg от 0 до 90°, три координаты centerInX1Mm, " +
            "положительная толщина thicknessMm. Поле holderPositionsMm должно отсутствовать.")] JsonElement setup,
        [Description("Объект с frame=X1, units=mm и двумя тройками XYZ lathe7 и axial11 " +
            "при заданном положении ручной оси B. Потеря точности при чтении координаты из JSON " +
            "даёт SWISS_HOLDER_PRECISION.")] JsonElement points)
    {
        var (p, basis) = ReadHolderLocalizationSetup(setup);
        if (points.ValueKind != JsonValueKind.Object) throw new McpException(HolderFormat);
        HolderPoints requested;
        try { requested = points.Deserialize<HolderPoints>(Input) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException(HolderFormat); }
        return JsonSerializer.Serialize(LocalizeHolderPoints(p, basis, requested, out _, points), JsonSerializerOptions.Web);
    }

    internal static object LocalizeHolderPoints(JsonElement setup, HolderPoints points, out HolderPositions? roundedCandidate)
    {
        var (p, basis) = ReadHolderLocalizationSetup(setup);
        return LocalizeHolderPoints(p, basis, points, out roundedCandidate);
    }

    private static (Setup Parameters, ManualB Basis) ReadHolderLocalizationSetup(JsonElement setup)
    {
        var p = ReadSetup(setup);
        if (p.HolderPositionsMm.ValueKind != JsonValueKind.Undefined) throw new McpException("SWISS_B_FORMAT");
        // A holder at its block origin gives the block frame without a default tool offset.
        return (p, CalculateManualB(p, new HolderPositions([0, 0, 0], [0, 0, 0])));
    }

    private static object LocalizeHolderPoints(Setup p, ManualB basis, HolderPoints requested,
        out HolderPositions? roundedCandidate, JsonElement? sourcePoints = null)
    {
        if (requested is not { Frame: "X1", Units: "mm", Lathe7.Length: 3, Axial11.Length: 3 })
            throw new McpException(HolderFormat);
        // Only caller-supplied JSON has an original decimal value. Snap points are computed in X1.
        if (sourcePoints is { } source)
        {
            if (!requested.Lathe7.All(double.IsFinite) || !requested.Axial11.All(double.IsFinite))
                throw new McpException(HolderRange);
            if (!JsonElement.DeepEquals(source, JsonSerializer.SerializeToElement(requested, Input)))
                throw new McpException(SwissWorker.HolderPrecisionError);
        }

        var positions = new HolderPositions(ToBlock(basis.Lathe7, requested.Lathe7),
            ToBlock(basis.Axial11, requested.Axial11));
        var exact = Reconstruct(positions);
        var rounded = new HolderPositions(positions.Lathe7.Select(SwissWorker.HolderXmlValue).ToArray(),
            positions.Axial11.Select(SwissWorker.HolderXmlValue).ToArray());
        roundedCandidate = null;
        object? xmlCandidate = null;
        if (SwissWorker.SupportedHolders(rounded))
        {
            var candidate = Reconstruct(rounded);
            roundedCandidate = rounded;
            xmlCandidate = new
            {
                holderPositionsMm = rounded, reconstructedInX1Mm = candidate.Points, deltaInX1Mm = candidate.Delta,
                changed = !positions.Lathe7.SequenceEqual(rounded.Lathe7) || !positions.Axial11.SequenceEqual(rounded.Axial11)
            };
        }
        return new
        {
            schema = "mm.swiss-holder-localization/1", template = "Type A (X2 - Y)", frame = "X1", units = "mm",
            effectiveDeg = basis.EffectiveDeg, holderPositionsMm = positions, reconstructedInX1Mm = exact.Points,
            deltaInX1Mm = exact.Delta, xmlCandidate, camVerified = false, motionChecked = false, chChecked = false
        };

        (HolderPositions Points, HolderPositions Delta) Reconstruct(HolderPositions local)
        {
            ManualB forward;
            try { forward = CalculateManualB(p, local); }
            catch (McpException e) when (e.Message == "SWISS_B_RANGE") { throw new McpException(HolderRange); }
            static double[] Origin(double[] matrix) => [matrix[3], matrix[7], matrix[11]];
            static double[] Delta(double[] actual, double[] input) =>
                [actual[0] - input[0], actual[1] - input[1], actual[2] - input[2]];
            var result = new HolderPositions(Origin(forward.Lathe7), Origin(forward.Axial11));
            var delta = new HolderPositions(Delta(result.Lathe7, requested.Lathe7), Delta(result.Axial11, requested.Axial11));
            if (!delta.Lathe7.All(double.IsFinite) || !delta.Axial11.All(double.IsFinite))
                throw new McpException(HolderRange);
            return (result, delta);
        }
    }

    private static double[] ToBlock(double[] frame, double[] point)
    {
        // For each rigid block use R^T (point - origin). The input is already at Initial - Design.
        double x = point[0] - frame[3], y = point[1] - frame[7], z = point[2] - frame[11];
        double Coordinate(int i) => frame[i] * x + frame[i + 4] * y + frame[i + 8] * z;
        double[] result = [Coordinate(0), Coordinate(1), Coordinate(2)];
        if (!result.All(double.IsFinite)) throw new McpException(HolderRange);
        return result;
    }
}
