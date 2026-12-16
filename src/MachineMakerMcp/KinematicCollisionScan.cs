using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private sealed record CollisionBody(KinematicNode Node, double[] Attachment, HullContact.Hull[] Hulls,
        long Cost, double[][] Poses);

    [McpServerTool(Name = "check_kinematic_collisions", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Проверить все активные пары изображений станка, кроме collisionPairs, используя предоставленные CH. " +
        "Результат различает пересечения CH, допуск, неполное покрытие и неразрешённые участки. CAM не запускается.")]
    public static Task<string> CheckKinematicCollisions(
        [Description(TreeContract)] JsonElement definition,
        [Description("Массив pathBodies из create_kinematic_draft либо объектов {nodeId,chPath,chSha256,draftOsdSha256?}.")]
        KinematicPathBody[] bodies,
        [Description("От 1 до 256 объектов {адрес:позиция}. Пропущенные оси для каждой позы берутся из home.")] JsonElement samples,
        [Description("Допуск вдоль оси проекции, мм.")] double toleranceMm = 0.001,
        [Description("Проверить участки между соседними позами при линейном изменении координат осей.")] bool continuous = false,
        [Description("Максимум записей о проблемных парах в ответе, от 0 до 256.")] int maxDetails = 64,
        CancellationToken cancellationToken = default,
        [Description(RobotInputContract)] JsonElement? robotInput = null) => Run(cancellationToken, async () =>
    {
        if (definition.ValueKind != JsonValueKind.Object || samples.ValueKind != JsonValueKind.Array ||
            samples.GetArrayLength() is < 1 or > 256 || bodies == null || bodies.Length > 512 ||
            (definition.TryGetProperty("nodes", out var nodes) &&
                (nodes.ValueKind != JsonValueKind.Array || nodes.GetArrayLength() > 512)) ||
            !double.IsFinite(toleranceMm) || toleranceMm <= 0 || maxDetails is < 0 or > 256)
            throw new McpException("KINEMATIC_COLLISION_INPUT");
        if (continuous && samples.GetArrayLength() < 2)
            throw new McpException("KINEMATIC_PATH_SEGMENT_REQUIRED");

        var tree = KinematicTree.ForCollision(definition, out var xml, out var normalization, out var usesXmlApproximation);
        var mapper = new RobotCommands(tree, xml, robotInput);
        var byId = tree.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var active = tree.Nodes.Where(n => n.Image != null && !tree.Equipment.IsInactive(n.Id)).ToArray();
        var supplied = new Dictionary<string, KinematicPathBody>(StringComparer.Ordinal);
        foreach (var body in bodies)
            if (body == null || string.IsNullOrWhiteSpace(body.NodeId) ||
                !byId.TryGetValue(body.NodeId, out var node) || node.Image == null || !supplied.TryAdd(body.NodeId, body))
                throw new McpException("KINEMATIC_COLLISION_BODY: " + body?.NodeId);

        var frames = new List<Dictionary<string, KinematicPoses.Pose>>();
        var waypoints = new List<Dictionary<string, double>>();
        foreach (var sample in samples.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sample.ValueKind != JsonValueKind.Object)
                throw new McpException("KINEMATIC_PATH_SAMPLE: " + frames.Count);
            var poses = KinematicPoses.Solve(tree, mapper.Convert(sample, path: true)).ToDictionary(p => p.Node.Id, StringComparer.Ordinal);
            frames.Add(poses);
            if (continuous)
                waypoints.Add(poses.Values.Where(p => p.Position.HasValue).ToDictionary(p => p.Node.Id, p => p.Position!.Value));
        }

        var empty = new List<string>();
        var missing = new List<string>();
        var unavailable = new List<object>();
        var loaded = new Dictionary<string, CollisionBody>(StringComparer.Ordinal);
        long bytesLeft = 128L * 1024 * 1024;
        bool Charge(int bytes)
        {
            bytesLeft -= bytes;
            return bytesLeft >= 0;
        }

        foreach (var node in active)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (bytesLeft <= 0) throw new McpException("KINEMATIC_COLLISION_INPUT_LIMIT");
                var image = node.Image!;
                var osd = await Snapshot(image.Path, image.Sha256, cancellationToken, limit: ChWorker.OsdLimit);
                if (!Charge(osd.Length)) throw new McpException("KINEMATIC_COLLISION_INPUT_LIMIT");
                if (osd.Length < 105) throw new InvalidDataException();
                if (MachineTools.IsMetadataOnly(osd, new OsdLines(), cancellationToken))
                {
                    if (!image.AllowEmptyAxis) throw new McpException("OSD_NO_PRIMITIVES");
                    empty.Add(node.Id);
                    continue;
                }
                if (!supplied.TryGetValue(node.Id, out var body))
                {
                    missing.Add(node.Id);
                    continue;
                }
                var hulls = await DecodePathBody(osd, body, normalization.GetValueOrDefault(node.Id), cancellationToken, Charge);
                var attachment = PathAttachment(tree, node, body, normalization);
                var poses = frames.Select(frame => PathToBase(frame[node.Id], attachment)).ToArray();
                loaded.Add(node.Id, new(node, attachment, hulls, PathPreparationCost(hulls), poses));
            }
            catch (McpException error) { unavailable.Add(new { node.Id, reason = error.Message }); }
            catch (InvalidDataException) { unavailable.Add(new { node.Id, reason = "OSD_INVALID" }); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { unavailable.Add(new { node.Id, reason = "OSD_IO_FAILED" }); }
        }

        var candidateNodes = active.Where(n => !empty.Contains(n.Id)).Select(n => n.Id).ToArray();
        var exclusions = CollisionExclusionMasks(definition, candidateNodes, xml);
        long samplePreparation = 30_000_000, sampleWork = 80_000_000;
        long sweepPreparation = 30_000_000, sweepWork = 80_000_000;
        int excluded = 0, uncovered = 0, separated = 0, overlap = 0, near = 0, unresolved = 0, incomplete = 0;
        var details = new List<object>();
        object? firstOverlap = null;
        for (int i = 0; i < candidateNodes.Length; i++)
        for (int j = i + 1; j < candidateNodes.Length; j++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string first = candidateNodes[i], second = candidateNodes[j];
            if (IsCollisionExcluded(exclusions, i, j))
            {
                excluded++;
                continue;
            }
            if (!loaded.TryGetValue(first, out var a) || !loaded.TryGetValue(second, out var b))
            {
                uncovered++;
                continue;
            }

            var result = ScanCollisionPair(tree, a, b, frames.Count, waypoints, toleranceMm, continuous,
                ref samplePreparation, ref sampleWork, ref sweepPreparation, ref sweepWork, cancellationToken);
            if (result.Incomplete) incomplete++;
            switch (result.Status)
            {
                case "separated": separated++; break;
                case "overlap": overlap++; break;
                case "within_tolerance": near++; break;
                default: unresolved++; break;
            }
            if (result.Status == "separated") continue;
            if (details.Count < maxDetails || (result.Status == "overlap" && firstOverlap == null))
            {
                var detail = new { first, second, result.Status, result.Incomplete, result.Reason, result.Sample,
                    result.Segment, result.FirstHull, result.SecondHull, result.WitnessFraction };
                if (result.Status == "overlap") firstOverlap ??= detail;
                if (details.Count < maxDetails) details.Add(detail);
            }
        }

        int checkedPairs = separated + overlap + near + unresolved;
        bool coverageComplete = uncovered == 0 && incomplete == 0 && missing.Count == 0 && unavailable.Count == 0;
        return new
        {
            schema = "mm.kinematic-collisions/1", tree.Name, units = "mm", angleUnits = "deg", toleranceMm,
            usesXmlApproximation, robotJointConversion = mapper.Report,
            sampleCount = frames.Count, sampledOnly = !continuous, interpolated = continuous,
            coverageComplete,
            separationProven = coverageComplete && checkedPairs > 0 && separated == checkedPairs &&
                (continuous || frames.Count == 1),
            status = overlap > 0 ? "overlap" : !coverageComplete ? "unresolved" : near > 0 ? "within_tolerance" :
                checkedPairs == 0 ? "no_pairs" : "separated",
            activeImages = active.Length, loadedBodies = loaded.Count, emptyNodes = empty, missingChNodes = missing,
            unavailableBodies = unavailable,
            pairs = new { excluded, uncovered, separated, overlap, withinTolerance = near, unresolved, incomplete },
            firstOverlap, details, detailsOmitted = checkedPairs - separated - details.Count,
            camVerified = false, shapeMatchChecked = false, definitionBranchActivityChecked = true
        };
    });
}
