using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "preview_workpiece_handoff", ReadOnly = true, Idempotent = true),
     Description("Моделирует владение деталью при последовательных передачах между TCP захватов в явном кинематическом дереве.")]
    public static string PreviewWorkpieceHandoff(
        [Description("Исходное definition.nodes с активными tool applications:[Gripper] и держателем workpiece.")] JsonElement definition,
        [Description("{workpiece,owner,positionToleranceMm?,angleToleranceDeg?,samples:[{time,positions?,closed,transfer?:{from,to,origin?,rotation?}}]}. " +
            "closed — ID закрытых TCP. origin/rotation задают ожидаемую раму детали в принимающем TCP.")] JsonElement scenario,
        CancellationToken cancellationToken = default)
    {
        var tree = KinematicTree.ForPreview(definition);
        var fields = KinematicTree.Fields(scenario, "handoff", "workpiece", "owner", "positionToleranceMm", "angleToleranceDeg", "samples");
        string workpiece = Id(fields, "workpiece", "handoff");
        string owner = Id(fields, "owner", "handoff");
        var grippers = tree.Nodes.Where(node => !tree.Equipment.IsInactive(node.Id) &&
            node.Kind == "tool" && node.Applications?.Contains("Gripper") == true)
            .ToDictionary(node => node.Id, StringComparer.Ordinal);
        CheckGripper(owner);
        if (!tree.Nodes.Any(node => node.Id == workpiece && node.Kind == "workpiece" && !tree.Equipment.IsInactive(node.Id)))
            throw HandoffError("expected an active workpiece node");
        double positionTolerance = Bounded(fields["positionToleranceMm"], "positionToleranceMm", 0.1, 1000);
        double angleTolerance = Bounded(fields["angleToleranceDeg"], "angleToleranceDeg", 0.1, 180);
        var samples = fields["samples"];
        if (samples.ValueKind != JsonValueKind.Array || samples.GetArrayLength() is < 1 or > 512)
            throw HandoffError("samples must contain 1–512 entries");

        var results = new List<object>();
        double previous = -1;
        double[]? local = null;
        foreach (var sample in samples.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var step = KinematicTree.Fields(sample, "sample", "time", "positions", "closed", "transfer");
            double time = Bounded(step["time"], "time", null, double.MaxValue);
            if (time <= previous) throw HandoffError("sample times must be strictly increasing");
            previous = time;
            var closedField = step["closed"];
            if (closedField.ValueKind != JsonValueKind.Array || closedField.GetArrayLength() > grippers.Count)
                throw HandoffError("closed must be an array of distinct gripper TCP IDs");
            var closed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in closedField.EnumerateArray())
            {
                string tcp = KinematicTree.ReadText(item, "sample.closed");
                CheckGripper(tcp);
                if (!closed.Add(tcp)) throw HandoffError("duplicate closed TCP " + tcp);
            }
            if (!closed.Contains(owner)) throw HandoffError("current owner must hold the workpiece at sample " + results.Count);
            var positions = step["positions"].ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : step["positions"];
            var poses = KinematicPoses.Solve(tree, positions).ToDictionary(pose => pose.Node.Id, pose => pose.World);
            var ownerFrame = poses[owner];
            // Taking ownership preserves the authored position of the workpiece at the first pose.
            local ??= Relative(ownerFrame, poses[workpiece]);
            var world = KinematicPoses.Multiply(ownerFrame, local);
            object? transfer = null;
            if (step["transfer"].ValueKind != JsonValueKind.Undefined)
            {
                var request = KinematicTree.Fields(step["transfer"], "transfer", "from", "to", "origin", "rotation");
                string from = Id(request, "from", "transfer");
                string to = Id(request, "to", "transfer");
                CheckGripper(from);
                CheckGripper(to);
                if (from == to) throw HandoffError("transfer must specify two distinct TCPs");
                var target = grippers[to] with
                {
                    Origin = GraspVector(request["origin"], "transfer.origin"),
                    Rotation = GraspVector(request["rotation"], "transfer.rotation")
                };
                var desired = KinematicPoses.Multiply(poses[to], KinematicPoses.JointMatrix(target, 0, false));
                var error = Relative(desired, world);
                double distance = double.Hypot(double.Hypot(error[3], error[7]), error[11]);
                double cosine = Math.Clamp((error[0] + error[5] + error[10] - 1) / 2, -1, 1);
                double sine = double.Hypot(double.Hypot(error[9] - error[6], error[2] - error[8]), error[4] - error[1]) / 2;
                double angle = Math.Atan2(sine, cosine) * (180 / Math.PI);
                if (!double.IsFinite(distance) || !double.IsFinite(angle)) throw HandoffError("transfer frame exceeds numeric range");
                string status = from != owner ? "wrongOwner" : !closed.Contains(to) ? "receiverOpen" :
                    distance > positionTolerance || angle > angleTolerance ? "poseMismatch" : "transferred";
                if (status == "transferred")
                {
                    owner = to;
                    local = Relative(poses[to], world);
                }
                transfer = new { from, to, status, positionErrorMm = distance, angleErrorDeg = angle };
            }
            if (world.Any(value => !double.IsFinite(value)) || local.Any(value => !double.IsFinite(value)))
                throw HandoffError("workpiece frame exceeds numeric range");
            results.Add(new { time, owner, transfer, worldMatrix = world, ownerLocalMatrix = local });
        }
        return JsonSerializer.Serialize(new { schema = "mm.workpiece-handoff/1", workpiece, samples = results },
            JsonSerializerOptions.Web);

        void CheckGripper(string id)
        {
            if (!grippers.ContainsKey(id)) throw HandoffError("unknown or inactive gripper TCP " + id);
        }

        static string Id(Dictionary<string, JsonElement> input, string key, string path) =>
            KinematicTree.ReadText(input[key], path + "." + key);
    }

    private static double[] GraspVector(JsonElement value, string path)
    {
        if (value.ValueKind == JsonValueKind.Undefined) return [0, 0, 0];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
            throw HandoffError(path + " must contain three numbers");
        return value.EnumerateArray().Select(item => KinematicSettings.Number(item, path)).ToArray();
    }

    private static double Bounded(JsonElement value, string path, double? fallback, double maximum)
    {
        double number = value.ValueKind == JsonValueKind.Undefined && fallback.HasValue ? fallback.Value :
            KinematicSettings.Number(value, path);
        return number >= 0 && number <= maximum ? number : throw HandoffError(path + " is outside the allowed range");
    }

    private static double[] Relative(double[] reference, double[] target)
    {
        double[] inverse =
        [
            reference[0], reference[4], reference[8], 0,
            reference[1], reference[5], reference[9], 0,
            reference[2], reference[6], reference[10], 0,
            0, 0, 0, 1
        ];
        double[] relative = KinematicPoses.Multiply(inverse, target);
        for (int row = 0; row < 12; row += 4)
            relative[row + 3] = inverse[row] * (target[3] - reference[3]) +
                inverse[row + 1] * (target[7] - reference[7]) + inverse[row + 2] * (target[11] - reference[11]);
        return relative;
    }

    private static McpException HandoffError(string message) => new("WORKPIECE_HANDOFF: " + message);
}
