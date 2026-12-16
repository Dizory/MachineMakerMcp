using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "preview_workpiece_handoff", ReadOnly = true, Idempotent = true),
     Description("Моделирует владение деталью при передачах между TCP захватов, источниками и движущимся носителем конвейера.")]
    public static string PreviewWorkpieceHandoff(
        [Description("Исходное definition.nodes с активными tool applications:[Gripper] и держателем workpiece.")] JsonElement definition,
        [Description("{workpiece,owner,sources?:[{id,node,origin?,rotation?}],conveyor?:{id,anchor?,definition,motion,loadId,origin?,rotation?}," +
            "positionToleranceMm?,angleToleranceDeg?,samples:[{time,positions?,closed,transfer?:{from,to,origin?,rotation?}}]}. " +
            "closed — ID закрытых TCP. origin/rotation задают ожидаемую раму детали у принимающего владельца.")] JsonElement scenario,
        CancellationToken cancellationToken = default)
    {
        var tree = KinematicTree.ForPreview(definition);
        var fields = KinematicTree.Fields(scenario, "handoff", "workpiece", "owner", "positionToleranceMm", "angleToleranceDeg", "samples",
            "sources", "conveyor");
        string workpiece = Id(fields, "workpiece", "handoff");
        string owner = Id(fields, "owner", "handoff");
        var grippers = tree.Nodes.Where(node => !tree.Equipment.IsInactive(node.Id) &&
            node.Kind == "tool" && node.Applications?.Contains("Gripper") == true)
            .ToDictionary(node => node.Id, StringComparer.Ordinal);
        if (!tree.Nodes.Any(node => node.Id == workpiece && node.Kind == "workpiece" && !tree.Equipment.IsInactive(node.Id)))
            throw HandoffError("expected an active workpiece node");
        double positionTolerance = Bounded(fields["positionToleranceMm"], "positionToleranceMm", 0.1, 1000);
        double angleTolerance = Bounded(fields["angleToleranceDeg"], "angleToleranceDeg", 0.1, 180);
        var samples = fields["samples"];
        if (samples.ValueKind != JsonValueKind.Array || samples.GetArrayLength() is < 1 or > 512)
            throw HandoffError("samples must contain 1–512 entries");

        var steps = samples.EnumerateArray().Select(sample =>
            KinematicTree.Fields(sample, "sample", "time", "positions", "closed", "transfer")).ToArray();
        var times = steps.Select(step => Bounded(step["time"], "time", null, double.MaxValue)).ToArray();
        if (times.Zip(times.Skip(1)).Any(pair => pair.First >= pair.Second))
            throw HandoffError("sample times must be strictly increasing");
        var endpoints = grippers.Keys.ToDictionary(id => id, id => new HandoffEndpoint(id, true, [0, 0, 0], [0, 0, 0]),
            StringComparer.Ordinal);
        var sourceField = fields["sources"];
        if (sourceField.ValueKind != JsonValueKind.Undefined)
        {
            if (sourceField.ValueKind != JsonValueKind.Array || sourceField.GetArrayLength() > 32)
                throw HandoffError("sources must contain up to 32 entries");
            foreach (var source in sourceField.EnumerateArray())
            {
                var input = KinematicTree.Fields(source, "source", "id", "node", "origin", "rotation");
                string id = Id(input, "id", "source");
                AddEndpoint(id, ActiveNode(Id(input, "node", "source")), input, "source");
            }
        }

        string? conveyorId = null, loadId = null;
        ConveyorMotion.Result? conveyor = null;
        if (fields["conveyor"].ValueKind != JsonValueKind.Undefined)
        {
            var input = KinematicTree.Fields(fields["conveyor"], "conveyor", "id", "anchor", "definition", "motion",
                "loadId", "origin", "rotation");
            conveyorId = Id(input, "id", "conveyor");
            loadId = Id(input, "loadId", "conveyor");
            string anchor = ActiveNode(KinematicTree.ReadText(input["anchor"], "conveyor.anchor", "Base"));
            AddEndpoint(conveyorId, anchor, input, "conveyor");
            if (input["motion"].ValueKind != JsonValueKind.Object)
                throw HandoffError("conveyor.motion must be an object");
            var motion = JsonNode.Parse(input["motion"].GetRawText())!.AsObject();
            if (motion.ContainsKey("times") || motion.ContainsKey("axisMode") ||
                motion.ContainsKey("positionToleranceMm") || motion.ContainsKey("angleToleranceDeg"))
                throw HandoffError("conveyor.motion uses the handoff sample times and accepts no XML axis settings");
            motion["times"] = JsonSerializer.SerializeToNode(times);
            try
            {
                conveyor = ConveyorMotion.Preview(input["definition"], JsonSerializer.SerializeToElement(motion), cancellationToken);
            }
            catch (InvalidDataException ex) { throw HandoffError(ex.Message); }
            if (!conveyor.Placements.Any(placement => placement.Load.Id == loadId))
                throw HandoffError("unknown conveyor load " + loadId);
        }
        _ = Endpoint(owner);

        var results = new List<object>();
        double[]? local = null;
        for (int i = 0; i < steps.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var step = steps[i];
            double time = times[i];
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
            var current = Endpoint(owner);
            if (current.Gripper && !closed.Contains(owner))
                throw HandoffError("current owner must hold the workpiece at sample " + i);
            var positions = step["positions"].ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : step["positions"];
            var poses = KinematicPoses.Solve(tree, positions).ToDictionary(pose => pose.Node.Id, pose => pose.World);
            var carrier = conveyor?.Samples[i].Loads.SingleOrDefault(load => load.LoadId == loadId);
            var ownerFrame = Frame(owner, current) ?? throw HandoffError("current conveyor carrier is unavailable at sample " + i);
            // A gripper starts at the authored grasp. A source or carrier starts at its declared seat.
            local ??= current.Gripper ? Relative(ownerFrame, poses[workpiece]) : Pose(current.Origin, current.Rotation);
            var world = KinematicPoses.Multiply(ownerFrame, local);
            object? transfer = null;
            if (step["transfer"].ValueKind != JsonValueKind.Undefined)
            {
                var request = KinematicTree.Fields(step["transfer"], "transfer", "from", "to", "origin", "rotation");
                string from = Id(request, "from", "transfer");
                string to = Id(request, "to", "transfer");
                _ = Endpoint(from);
                var target = Endpoint(to);
                if (from == to) throw HandoffError("transfer must specify two distinct owners");
                var targetFrame = Frame(to, target);
                double[] origin = request["origin"].ValueKind == JsonValueKind.Undefined ? target.Origin :
                    GraspVector(request["origin"], "transfer.origin");
                double[] rotation = request["rotation"].ValueKind == JsonValueKind.Undefined ? target.Rotation :
                    GraspVector(request["rotation"], "transfer.rotation");
                double? distance = null, angle = null;
                if (targetFrame != null)
                {
                    var desired = KinematicPoses.Multiply(targetFrame, Pose(origin, rotation));
                    var error = Relative(desired, world);
                    distance = double.Hypot(double.Hypot(error[3], error[7]), error[11]);
                    double cosine = Math.Clamp((error[0] + error[5] + error[10] - 1) / 2, -1, 1);
                    double sine = double.Hypot(double.Hypot(error[9] - error[6], error[2] - error[8]), error[4] - error[1]) / 2;
                    angle = Math.Atan2(sine, cosine) * (180 / Math.PI);
                    if (!double.IsFinite(distance.Value) || !double.IsFinite(angle.Value))
                        throw HandoffError("transfer frame exceeds numeric range");
                }
                string status = from != owner ? "wrongOwner" : target.Gripper && !closed.Contains(to) ? "receiverOpen" :
                    targetFrame == null ? "receiverUnavailable" :
                    distance > positionTolerance || angle > angleTolerance ? "poseMismatch" : "transferred";
                if (status == "transferred")
                {
                    owner = to;
                    local = Relative(targetFrame!, world);
                }
                transfer = new { from, to, status, positionErrorMm = distance, angleErrorDeg = angle };
            }
            if (world.Any(value => !double.IsFinite(value)) || local.Any(value => !double.IsFinite(value)))
                throw HandoffError("workpiece frame exceeds numeric range");
            results.Add(new { time, owner, transfer, worldMatrix = world, ownerLocalMatrix = local,
                conveyor = carrier == null ? null : new { conveyorId, loadId, carrier.SectionId, carrier.RouteDistance, carrier.State } });

            double[]? Frame(string id, HandoffEndpoint endpoint)
            {
                var anchor = poses[endpoint.Node];
                if (id != conveyorId) return anchor;
                if (carrier == null || carrier.State == "finished") return null;
                const double degrees = 180 / Math.PI;
                return KinematicPoses.Multiply(anchor, Pose(carrier.Position, [carrier.Frame.Pitch * degrees, 0, carrier.Frame.Yaw * degrees]));
            }
        }
        return JsonSerializer.Serialize(new { schema = "mm.workpiece-handoff/1", workpiece, samples = results },
            JsonSerializerOptions.Web);

        void CheckGripper(string id)
        {
            if (!grippers.ContainsKey(id)) throw HandoffError("unknown or inactive gripper TCP " + id);
        }

        HandoffEndpoint Endpoint(string id) => endpoints.TryGetValue(id, out var endpoint) ? endpoint :
            throw HandoffError("unknown or inactive owner " + id);

        void AddEndpoint(string id, string node, Dictionary<string, JsonElement> input, string path)
        {
            if (!endpoints.TryAdd(id, new(node, false, GraspVector(input["origin"], path + ".origin"),
                GraspVector(input["rotation"], path + ".rotation"))))
                throw HandoffError("duplicate owner ID " + id);
        }

        string ActiveNode(string id) => tree.Nodes.Any(node => node.Id == id && !tree.Equipment.IsInactive(id)) &&
            id != workpiece ? id : throw HandoffError("expected an active independent endpoint frame " + id);

        static string Id(Dictionary<string, JsonElement> input, string key, string path) =>
            KinematicTree.ReadText(input[key], path + "." + key);
    }

    private sealed record HandoffEndpoint(string Node, bool Gripper, double[] Origin, double[] Rotation);

    private static double[] Pose(double[] origin, double[] rotation) =>
        KinematicPoses.JointMatrix(new KinematicNode("HandoffFrame", null, "fixed", origin, [0, 0, 1], null, 0, 0, 0, 0, "", 1, 0, null)
            with { Rotation = rotation }, 0, false);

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
