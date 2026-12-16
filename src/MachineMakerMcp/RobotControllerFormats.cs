using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class RobotControllerFormats
{
    private const string Abb = "abbRapidConfdata";
    private const string Kuka = "kukaKss83StatusTurn";
    private const string Fanuc = "fanucConfig146";
    private static readonly int[] Axes146 = [0, 3, 5];
    private static readonly string[] FanucPlacements = ["N U T", "N U B", "N D T", "N D B", "F U T", "F U B", "F D T", "F D B"];
    private static readonly Regex FanucConfig = new(@"\A\s*([NF])\s+([UD])\s+([TB])\s*,\s*([+-]?\d+)\s*,\s*([+-]?\d+)\s*,\s*([+-]?\d+)\s*\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public sealed record Observation(JsonElement Configuration, RobotControllerConfigurationCodec.Flips Flips);
    public sealed record Branch(int Code, RobotControllerConfigurationCodec.Flips Flips);
    public sealed record AbbSerialGeometry(bool WristBehindAxis1, bool WristBehindLowerArm);

    [McpServerTool(Name = "inspect_robot_controller_formats", ReadOnly = true, Idempotent = true),
     Description("Показать встроенные форматы конфигурации и части, определяемые геометрией робота.")]
    public static string InspectRobotControllerFormats() => JsonSerializer.Serialize(new
    {
        formats = new object[]
        {
            new { format = Abb, payload = "[cf1,cf4,cf6,cfx]", calibratedField = "cfx", axisModel = "serialQuarterRevolutions146" },
            new { format = Kuka, payload = "{S,T}", calibratedField = "S", axisModel = "sixAxisSignMask" },
            new { format = Fanuc, payload = "N U T, 0, 0, 0", calibratedField = "placement", axisModel = "turnAxes146" }
        },
        conventions = new { angles = "controllerDegrees", principalRange = "[-180,180)", turns = "signedRevolutions" }
    }, JsonSerializerOptions.Web);

    [McpServerTool(Name = "fit_robot_controller_configuration", ReadOnly = true, Idempotent = true),
     Description("Построить соответствие марочного статуса и переключений ветвей IK по парам наблюдений. Формат можно определить из записи.")]
    public static string FitRobotControllerConfiguration(Observation[] observations, string? format = null)
    {
        if (observations is not { Length: >= 1 and <= 256 } || observations.Any(o => o == null || o.Flips == null))
            throw Error("expected between 1 and 256 configuration observations");
        format = ReadFormat(observations[0].Configuration, format);
        var byCode = new Dictionary<int, RobotControllerConfigurationCodec.Flips>();
        var byBranch = new Dictionary<RobotControllerConfigurationCodec.Flips, int>();
        foreach (var observation in observations)
        {
            var code = ReadPayload(observation.Configuration, format).Code;
            if ((byCode.TryGetValue(code, out var previous) && previous != observation.Flips) ||
                (byBranch.TryGetValue(observation.Flips, out int otherCode) && otherCode != code))
                throw Error("observations do not define a reversible status mapping for this robot");
            byCode[code] = observation.Flips;
            byBranch[observation.Flips] = code;
        }
        return JsonSerializer.Serialize(new
        {
            schema = "mm.controller-branch-profile/1", format,
            branches = byCode.OrderBy(p => p.Key).Select(p => new Branch(p.Key, p.Value)),
            observedBranches = byCode.Count
        }, JsonSerializerOptions.Web);
    }

    [McpServerTool(Name = "convert_robot_controller_configuration", ReadOnly = true, Idempotent = true),
     Description("Прочитать или построить ABB RAPID confdata, KUKA KSS 8.3 S/T и FANUC CONFIG с оборотами J1/J4/J6. Статус можно получить из профиля наблюдений.")]
    public static string ConvertRobotControllerConfiguration(
        JsonElement? configuration = null, string? format = null, double[]? anglesDeg = null,
        int? branchCode = null, RobotControllerConfigurationCodec.Flips? flips = null, Branch[]? branches = null,
        double[]? principalAnglesDeg = null, int[]? revolutions = null, AbbSerialGeometry? abbSerialGeometry = null)
    {
        bool decoding = configuration.HasValue;
        format = ReadFormat(configuration.GetValueOrDefault(), format);
        if (abbSerialGeometry != null && (decoding || format != Abb))
            throw Error("ABB serial geometry is only used when encoding ABB confdata");
        var byCode = new Dictionary<int, RobotControllerConfigurationCodec.Flips>();
        var byBranch = new Dictionary<RobotControllerConfigurationCodec.Flips, int>();
        foreach (var branch in branches ?? [])
        {
            if (branch == null || branch.Flips == null || branch.Code < 0 ||
                !byCode.TryAdd(branch.Code, branch.Flips) || !byBranch.TryAdd(branch.Flips, branch.Code))
                throw Error("expected a reversible profile of unique status and branch pairs");
        }
        if (anglesDeg != null && principalAnglesDeg != null ||
            anglesDeg != null && !GoodAngles(anglesDeg) ||
            principalAnglesDeg != null && (!GoodAngles(principalAnglesDeg) ||
                principalAnglesDeg.Any(v => v < -180 || v >= 180)) ||
            revolutions != null && (revolutions.Length != 6 || principalAnglesDeg == null))
            throw Error("expected six full angles or six principal angles with optional revolutions");

        Payload payload;
        if (decoding)
        {
            if (branchCode.HasValue || flips != null) throw Error("status and flips are outputs when decoding");
            payload = ReadPayload(configuration!.Value, format);
            byCode.TryGetValue(payload.Code, out flips);
            if (anglesDeg == null && principalAnglesDeg != null)
            {
                if (revolutions != null)
                    anglesDeg = principalAnglesDeg.Select((angle, i) => Math.FusedMultiplyAdd(360, revolutions[i], angle)).ToArray();
                else if (format is Abb or Fanuc)
                {
                    // A quarter identifies a unique integer revolution of its principal angle.
                    var restored = new double?[6];
                    for (int i = 0; i < Axes146.Length; i++)
                    {
                        int axis = Axes146[i];
                        if (format == Fanuc)
                        {
                            int count = payload.Values[i];
                            double phase = principalAnglesDeg[axis];
                            // FANUC assigns both half-turn boundaries away from zero.
                            if (phase == -180 && count < 0) phase = 180;
                            double fullAngle = Math.FusedMultiplyAdd(360, count, phase);
                            if (FanucTurn(fullAngle) != count) throw Error("principal angle does not match the FANUC turn count");
                            restored[axis] = fullAngle;
                            continue;
                        }
                        int phaseQuarter = Quarter(principalAnglesDeg[axis]);
                        long delta = (long)payload.Values[i] - phaseQuarter;
                        if (delta % 4 != 0) throw Error("principal angle does not belong to the supplied ABB quarter");
                        restored[axis] = Math.FusedMultiplyAdd(360, delta / 4, principalAnglesDeg[axis]);
                    }
                    return Result(payload, flips, restored, principalAnglesDeg, null);
                }
            }
            if (anglesDeg != null && !GetAxisCodes(format, anglesDeg).SequenceEqual(payload.Values))
                throw Error("angles disagree with the controller configuration");
        }
        else
        {
            if (anglesDeg == null)
            {
                if (principalAnglesDeg == null || revolutions == null)
                    throw Error("encoding requires six full angles or principal angles and revolutions");
                anglesDeg = principalAnglesDeg.Select((angle, i) => Math.FusedMultiplyAdd(360, revolutions[i], angle)).ToArray();
            }
            if (flips != null)
            {
                if (!byBranch.TryGetValue(flips, out int observed) || branchCode.HasValue && branchCode != observed)
                    throw Error("branch is missing from the observed profile or conflicts with the supplied status");
                branchCode = observed;
            }
            if (abbSerialGeometry != null)
            {
                if (anglesDeg[4] == 0) throw Error("axis 5 is on the ABB configuration boundary");
                int geometricCode = (abbSerialGeometry.WristBehindAxis1 ? 4 : 0) +
                    (abbSerialGeometry.WristBehindLowerArm ? 2 : 0) + (anglesDeg[4] < 0 ? 1 : 0);
                if (branchCode.HasValue && branchCode != geometricCode)
                    throw Error("ABB geometry conflicts with the supplied status or observed profile");
                branchCode = geometricCode;
            }
            if (branchCode is null or < 0) throw Error("provide a controller status or a branch from an observed profile");
            if (flips == null) byCode.TryGetValue(branchCode.Value, out flips);
            if (format == Abb && branchCode > 7) throw Error("expected cfx from 0 to 7 for ABB serial-link robots");
            if (format == Fanuc && branchCode >= FanucPlacements.Length) throw Error("unknown FANUC placement index");
            payload = new(branchCode.Value, GetAxisCodes(format, anglesDeg));
        }

        if (anglesDeg != null)
        {
            revolutions = anglesDeg.Select(SignedRevolutions).ToArray();
            principalAnglesDeg = anglesDeg.Select((angle, i) => Math.FusedMultiplyAdd(-360, revolutions[i], angle)).ToArray();
        }
        return Result(payload, flips, anglesDeg?.Select(a => (double?)a).ToArray(), principalAnglesDeg, revolutions);

        string Result(Payload data, RobotControllerConfigurationCodec.Flips? branch, double?[]? angles,
            double[]? principal, int[]? turns) => JsonSerializer.Serialize(new
        {
            schema = "mm.controller-configuration/1", format,
            configuration = format switch
            {
                Abb => (object)new[] { data.Values[0], data.Values[1], data.Values[2], data.Code },
                Fanuc => FormattableString.Invariant($"{FanucPlacements[data.Code]}, {data.Values[0]}, {data.Values[1]}, {data.Values[2]}"),
                _ => new Dictionary<string, int> { ["S"] = data.Code, ["T"] = data.Values[0] }
            },
            branchCode = data.Code, flips = branch, anglesDeg = angles,
            abbSerialState = format == Abb ? new
            {
                wristBehindAxis1 = (data.Code & 4) != 0, wristBehindLowerArm = (data.Code & 2) != 0,
                axis5Negative = (data.Code & 1) != 0
            } : null,
            principalAnglesDeg = principal, revolutions = turns,
            negativeAxes = format == Kuka ? Enumerable.Range(0, 6).Select(i => (data.Values[0] & (1 << i)) != 0).ToArray() : null
        }, JsonSerializerOptions.Web);
    }

    private sealed record Payload(int Code, int[] Values);
    private static bool GoodAngles(double[] angles) => angles.Length == 6 && angles.All(double.IsFinite);

    private static string ReadFormat(JsonElement input, string? format)
    {
        format ??= input.ValueKind switch
        {
            JsonValueKind.Array when input.GetArrayLength() == 4 => Abb,
            JsonValueKind.Object when HasKukaKeys(input) => Kuka,
            JsonValueKind.String when FanucConfig.IsMatch(input.GetString()!) => Fanuc,
            _ => throw Error("specify a known format or pass a recognized configuration record")
        };
        return format is Abb or Kuka or Fanuc ? format : throw Error("unknown controller format");
    }

    private static bool HasKukaKeys(JsonElement input) =>
        input.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(new[] { "S", "T" }, StringComparer.Ordinal);

    private static Payload ReadPayload(JsonElement input, string format)
    {
        if (format == Abb && input.ValueKind == JsonValueKind.Array && input.GetArrayLength() == 4)
        {
            var values = input.EnumerateArray().Select(ReadInt).ToArray();
            if (values[3] is >= 0 and <= 7) return new(values[3], values[..3]);
        }
        else if (format == Kuka && input.ValueKind == JsonValueKind.Object && HasKukaKeys(input))
        {
            int status = ReadInt(input.GetProperty("S")), turn = ReadInt(input.GetProperty("T"));
            if (status >= 0 && turn is >= 0 and <= 63) return new(status, [turn]);
        }
        else if (format == Fanuc && input.ValueKind == JsonValueKind.String &&
            FanucConfig.Match(input.GetString()!) is { Success: true } match)
        {
            string placement = $"{match.Groups[1].Value} {match.Groups[2].Value} {match.Groups[3].Value}";
            int[] turns = Enumerable.Range(4, 3).Select(i =>
                int.TryParse(match.Groups[i].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int turn)
                    ? turn : throw Error("FANUC turn count exceeds the signed integer range")).ToArray();
            return new(Array.IndexOf(FanucPlacements, placement), turns);
        }
        throw Error("invalid configuration record for " + format);
    }

    private static int[] GetAxisCodes(string format, double[] angles) => format switch
    {
        Abb => Axes146.Select(i => Quarter(angles[i])).ToArray(),
        Fanuc => Axes146.Select(i => FanucTurn(angles[i])).ToArray(),
        _ => [Enumerable.Range(0, 6).Where(i => angles[i] < 0).Sum(i => 1 << i)]
    };

    private static int FanucTurn(double angle) =>
        angle < 0 ? -SignedRevolutions(-angle) : SignedRevolutions(angle);

    private static int SignedRevolutions(double angle)
    {
        double count = Math.Floor(angle / 360);
        if (Math.FusedMultiplyAdd(-360, count, angle) >= 180) count++;
        return BoundedInt(count);
    }

    private static int Quarter(double angle)
    {
        double count = Math.Floor(angle / 90);
        double remainder = Math.FusedMultiplyAdd(-90, count, angle);
        return BoundedInt(remainder < 0 ? count - 1 : remainder >= 90 ? count + 1 : count);
    }
    private static int ReadInt(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int integer)
            ? integer : throw Error("configuration fields must be signed integers");
    private static int BoundedInt(double value) => double.IsFinite(value) && value >= int.MinValue && value <= int.MaxValue
        ? (int)value : throw Error("rotation index exceeds the signed integer range");
    private static McpException Error(string message) => new("ROBOT_CONTROLLER_FORMAT: " + message);
}
