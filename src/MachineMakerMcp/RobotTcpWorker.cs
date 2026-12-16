using System.Text.Json;

namespace MachineMakerMcp;

internal static partial class RobotTcpWorker
{
    internal const string InputError = "ROBOT_TCP_INPUT_INVALID";
    private const string ProfileError = "ROBOT_TCP_PROFILE_UNAVAILABLE";
    private const string OutputError = "ROBOT_TCP_POSE_INVALID";
    private const string Schema = "mm.native-robot-tcp/1";
    private const string ProfileBaseline = "19.0.0.5";
    private static readonly string[] Orientations = ["Default", "XPositive", "XNegative", "YPositive", "YNegative", "ZNegative"];

    internal sealed record Job(string? Template, double[]? Position, double[]? Rotation,
        double? ToolLength, string? ToolOrientation, string? NodeId = null, JsonElement? MeasuredFrame = null,
        bool AcceptProfileMapping = false, RobotTcpTools.RotationTurn[]? RotationTurns = null, JsonElement? TcpProfile = null);

    internal static void Validate(Job job, string? rotationUnits = null)
    {
        if (job.Template == null)
        {
            if (job.Position != null || job.Rotation != null || job.ToolLength != null || job.ToolOrientation != null || job.NodeId != null || job.MeasuredFrame.HasValue || job.AcceptProfileMapping || job.RotationTurns != null || job.TcpProfile.HasValue)
                throw new InvalidDataException(InputError);
            return;
        }

        if (job.MeasuredFrame.HasValue)
        {
            if (job.Position != null || job.Rotation != null || job.ToolLength.HasValue || job.ToolOrientation != null || job.AcceptProfileMapping || job.RotationTurns != null || job.TcpProfile.HasValue)
                throw new InvalidDataException(InputError);
            return;
        }

        if (string.IsNullOrWhiteSpace(job.Template) || job.Template.Length > 128 ||
            job.Template.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') ||
            job.Position is not { Length: 3 } || !Numeric(job.Position) ||
            job.Rotation is not { Length: 3 or 4 } || !Numeric(job.Rotation) ||
            job.ToolLength is not double length || !float.IsFinite((float)length) ||
            (job.ToolOrientation != null && !Orientations.Contains(job.ToolOrientation)))
            throw new InvalidDataException(InputError);

        if (rotationUnits == null) return;
        bool quaternion = rotationUnits == "quaternion";
        if (job.Rotation.Length != (quaternion ? 4 : 3) ||
            (quaternion && Math.Abs(job.Rotation.Sum(value => value * value) - 1) > 1e-6))
            throw new InvalidDataException(InputError);
    }

    private static bool Numeric(IEnumerable<double> values) => values.All(value => float.IsFinite((float)value));

    internal static string Calculate(Job job)
    {
        Validate(job);
        if (job.Template == null)
        {
            return JsonSerializer.Serialize(new
            {
                schema = Schema, editorVersion = (string?)null, profileBaseline = ProfileBaseline, standalone = true,
                authorProfileSchema = AuthorProfileSchema, positionUnits = "mm", toolOrientations = Orientations,
                profiles = Profiles.Select(profile => new
                {
                    profile.Template, profile.Brand, profile.RotationFields, profile.RotationUnits,
                    profile.Format, profile.MappingStatus, requiresMappingChoice = profile.MappingStatus != "Behaviour", orderSource = profile.Rules?.OrderSource, available = profile.Rules != null
                })
            }, JsonSerializerOptions.Web);
        }

        var profile = job.TcpProfile is { } author ? ReadAuthorProfile(author, job.Template) : Profile(job.Template);
        var rules = profile.Rules!;
        var pose = ResolvePose(profile, job);
        string orientation = job.ToolOrientation ?? "Default";

        return JsonSerializer.Serialize(new
        {
            schema = Schema, editorVersion = (string?)null, profileBaseline = ProfileBaseline, standalone = true,
            profile.Template, profile.Brand, rotationFields = job.RotationTurns == null ? profile.RotationFields : new[] { "R1", "R2", "R3" }, rotationUnits = job.RotationTurns == null ? profile.RotationUnits : "deg", profile.MappingStatus,
            orderSource = job.RotationTurns == null ? rules.OrderSource : "author",
            mappingChoice = job.MeasuredFrame.HasValue ? "measuredFrame" : job.RotationTurns != null ? "author" : job.TcpProfile.HasValue ? "authorProfile" : "mm19Behaviour",
            tcpProfile = job.TcpProfile, positionUnits = "mm", toolOrientation = job.MeasuredFrame.HasValue ? null : orientation, toolLength = job.ToolLength,
            tcpInToolOwner = pose.Frame, tcpVisualWithOwnerAtConnector = pose.Visual,
            frameEdit = KinematicTcp.FrameEdit(job.NodeId, pose.Frame)
        }, JsonSerializerOptions.Web);
    }

    internal static IEnumerable<string> ProfileIds => Profiles.Where(p => p.Rules != null).Select(p => p.Template);

    internal static NativeProfile? FindProfile(string template) =>
        Profiles.FirstOrDefault(p => p.Template == template && p.Rules != null);

    internal static NativeProfile Profile(string template) =>
        FindProfile(template) ?? throw new InvalidDataException(ProfileError);

    internal static (double[] Frame, double[] Visual) ResolvePose(NativeProfile profile, Job job)
    {
        if (job.TcpProfile.HasValue && job.AcceptProfileMapping) throw new InvalidDataException(InputError);
        Validate(job, job.RotationTurns == null ? profile.RotationUnits : "deg");
        var rules = profile.Rules!;
        if (!job.MeasuredFrame.HasValue && job.RotationTurns == null &&
            profile.MappingStatus is not ("Behaviour" or "Author") && !job.AcceptProfileMapping)
            throw new InvalidDataException("ROBOT_TCP_MAPPING_CHOICE_REQUIRED: provide measuredFrame, rotationTurns or acceptProfileMapping=true");
        if (job.RotationTurns is { } turns)
        {
            if (job.AcceptProfileMapping || job.TcpProfile.HasValue) throw new InvalidDataException(InputError);
            ValidateTurns(turns);
            rules = rules with { Turns = turns.Select(t => (t.Axis, t.Field)).ToArray() };
            profile = profile with { Mode = NativeRotation.Ordered };
        }
        string orientation = job.ToolOrientation ?? "Default";
        var pose = job.MeasuredFrame is { } measured
            ? KinematicTcp.ComposeMeasuredNative(rules, measured)
            : KinematicTcp.ComposeNative(profile, rules, job.Position!, job.Rotation!, job.ToolLength!.Value, orientation);
        if (!Numeric(pose.Frame) || !Numeric(pose.Visual) ||
            !AssemblyTools.IsRigid(pose.Frame) || !AssemblyTools.IsRigid(pose.Visual))
            throw new InvalidDataException(OutputError);

        return pose;
    }
}
