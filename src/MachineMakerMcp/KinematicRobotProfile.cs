using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class KinematicRobotLayout
{
    private static void ApplyRobotProfile(Dictionary<string, object?> node, string? template, JsonElement input)
    {
        const string context = "setup.nativeTcp";
        if (template == null)
        {
            if (input.ValueKind != JsonValueKind.Undefined) throw Error(context, "robotProfile is required");
            return;
        }

        try
        {
            JsonElement? author = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("tcpProfile", out var saved)
                ? saved : null;
            var profile = author is { } source ? RobotTcpWorker.ReadAuthorProfile(source, template) : RobotTcpWorker.FindProfile(template);
            if (profile == null)
            {
                if (!KinematicStandard.IsRobotLayout(template)) RobotTcpWorker.Profile(template);
                if (node.ContainsKey("origin") || node.ContainsKey("rotation"))
                    throw Error(context, "replaces tcp.origin and tcp.rotation");
                var measured = KinematicTree.Fields(input, context, "measuredFrame");
                ApplyMeasuredFrame(node, measured["measuredFrame"], context);
                return;
            }
            if (input.ValueKind == JsonValueKind.Undefined) return;
            if (node.ContainsKey("origin") || node.ContainsKey("rotation"))
                throw Error(context, "replaces tcp.origin and tcp.rotation");
            var fields = KinematicTree.Fields(input, context, "position", "rotation", "toolLength",
                "toolOrientation", "measuredFrame", "acceptProfileMapping", "rotationTurns", "tcpProfile");
            bool panelMapping = fields["measuredFrame"].ValueKind == JsonValueKind.Undefined;
            var accepts = fields["acceptProfileMapping"];
            if (accepts.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
                throw Error(context + ".acceptProfileMapping", "expected boolean");
            RobotTcpTools.RotationTurn[]? turns = null;
            var rawTurns = fields["rotationTurns"];
            if (rawTurns.ValueKind != JsonValueKind.Undefined)
            {
                if (rawTurns.ValueKind != JsonValueKind.Array || rawTurns.GetArrayLength() != 3)
                    throw Error(context + ".rotationTurns", "expected three turns");
                turns = rawTurns.EnumerateArray().Select(turn =>
                {
                    var pair = KinematicTree.Fields(turn, context + ".rotationTurns", "axis", "field");
                    if (pair["axis"].ValueKind != JsonValueKind.Number || !pair["axis"].TryGetInt32(out int axis) ||
                        pair["field"].ValueKind != JsonValueKind.Number || !pair["field"].TryGetInt32(out int field))
                        throw Error(context + ".rotationTurns", "expected integer axis and field");
                    return new RobotTcpTools.RotationTurn(axis, field);
                }).ToArray();
            }
            var job = new RobotTcpWorker.Job(template,
                Vector("position"), Vector("rotation"),
                fields["toolLength"].ValueKind == JsonValueKind.Undefined ? null : Number(fields["toolLength"], "toolLength"),
                fields["toolOrientation"].ValueKind == JsonValueKind.Undefined ? null :
                    KinematicTree.ReadText(fields["toolOrientation"], context + ".toolOrientation"),
                MeasuredFrame: panelMapping ? null : fields["measuredFrame"],
                AcceptProfileMapping: accepts.ValueKind == JsonValueKind.True, RotationTurns: turns, TcpProfile: author);
            var frame = RobotTcpWorker.ResolvePose(profile, job).Frame;
            SetFrame(node, frame);

            double[]? Vector(string key)
            {
                var value = fields[key];
                if (value.ValueKind == JsonValueKind.Undefined) return null;
                if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 4)
                    throw Error(context + "." + key, "expected vector");
                return value.EnumerateArray().Select(e => Number(e, key)).ToArray();
            }
        }
        catch (InvalidDataException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    private static Dictionary<string, object?> MeasuredHolder(JsonElement input, string id, string kind, string parent, string context)
    {
        var fields = kind == "tool"
            ? KinematicTree.Fields(input, context, "measuredFrame", "number", "channel", "applications")
            : KinematicTree.Fields(input, context, "measuredFrame", "number", "channel");
        var node = Node(id, kind, parent);
        node["number"] = 1;
        Copy(node, fields, "measuredFrame");
        ApplyMeasuredFrame(node, fields["measuredFrame"], context);
        return node;
    }

    private static void ApplyMeasuredFrame(Dictionary<string, object?> node, JsonElement measured, string context)
    {
        string key = context + ".measuredFrame";
        if (measured.ValueKind != JsonValueKind.Array || measured.GetArrayLength() != 16)
            throw Error(key, "expected a measured 4x4 matrix by rows");
        var frame = measured.EnumerateArray().Select(value =>
            value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && float.IsFinite((float)number)
                ? number : throw Error(key, "expected finite coordinates")).ToArray();
        if (!AssemblyTools.IsRigid(frame)) throw Error(key, "expected a proper rigid transformation");
        SetFrame(node, frame);
    }

    private static void SetFrame(Dictionary<string, object?> node, double[] frame)
    {
        node["origin"] = new[] { frame[3], frame[7], frame[11] };
        node["rotation"] = KinematicRobotBaseCalibration.FixedXyzAngles(frame);
    }

    private static double Number(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && float.IsFinite((float)number)
            ? number : throw Error("setup.nativeTcp." + key, "expected a finite number");
}
