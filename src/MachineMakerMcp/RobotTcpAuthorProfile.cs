using System.Text.Json;

namespace MachineMakerMcp;

internal static partial class RobotTcpWorker
{
    internal const string AuthorProfileSchema = "mm.robot-tcp-profile/1";

    internal static NativeProfile ReadAuthorProfile(JsonElement source, string template)
    {
        var fields = KinematicTree.Fields(source, "tcpProfile", "schema", "template", "rotationFields", "turns");
        if (fields["schema"].ValueKind != JsonValueKind.String || fields["schema"].GetString() != AuthorProfileSchema ||
            fields["template"].ValueKind != JsonValueKind.String || fields["template"].GetString() != template ||
            fields["rotationFields"].ValueKind != JsonValueKind.Array || fields["rotationFields"].GetArrayLength() != 3 ||
            fields["turns"].ValueKind != JsonValueKind.Array || fields["turns"].GetArrayLength() != 3)
            throw new InvalidDataException(InputError + ": invalid tcpProfile or template mismatch");

        var captions = fields["rotationFields"].EnumerateArray().Select(value =>
            KinematicTree.ReadText(value, "tcpProfile.rotationFields")).ToArray();
        if (captions.Any(caption => string.IsNullOrWhiteSpace(caption) || caption.Length > 32 || caption.Any(char.IsControl)) ||
            captions.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 3)
            throw new InvalidDataException(InputError + ": invalid tcpProfile.rotationFields");
        var turns = fields["turns"].EnumerateArray().Select(value =>
        {
            var turn = KinematicTree.Fields(value, "tcpProfile.turns", "axis", "field");
            if (turn["axis"].ValueKind != JsonValueKind.Number || !turn["axis"].TryGetInt32(out int axis) ||
                turn["field"].ValueKind != JsonValueKind.Number || !turn["field"].TryGetInt32(out int field))
                throw new InvalidDataException(InputError + ": invalid tcpProfile.turns");
            return new RobotTcpTools.RotationTurn(axis, field);
        }).ToArray();
        ValidateTurns(turns);
        var rules = FindProfile(template)?.Rules ?? new PoseRules([1, 2, 3], [], [0, 0, 0]);
        return new NativeProfile(template, "Author", "Ordered", captions, rules with
        {
            Turns = turns.Select(t => (t.Axis, t.Field)).ToArray(), OrderSource = "authorProfile"
        }, MappingStatus: "Author");
    }

    private static void ValidateTurns(RobotTcpTools.RotationTurn[] turns)
    {
        if (turns.Length != 3 || turns.Any(t => t == null || t.Axis is < 1 or > 3 || t.Field is < -3 or 0 or > 3) ||
            turns.Select(t => Math.Abs(t.Field)).Distinct().Count() != 3)
            throw new InvalidDataException(InputError + ": invalid rotation turns");
    }
}
