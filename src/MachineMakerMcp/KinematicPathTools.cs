using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public sealed record KinematicPathBody(string NodeId, string ChPath, string ChSha256, string? DraftOsdSha256 = null);

public static partial class OsdTools
{
    [McpServerTool(Name = "check_kinematic_path", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Проверить две CH-оболочки в заданных дискретных позах универсального дерева. " +
        "По умолчанию CH соответствует исходному OSD из image. Для CH из create_kinematic_draft передайте также draftOsdSha256 из images[].sha256. " +
        "Исключения collisionPairs отмечаются в результате. Между позами проверка не выполняется, CAM не запускается.")]
    public static Task<string> CheckKinematicPath(
        [Description(TreeContract)] JsonElement definition,
        [Description("Первое тело {nodeId,chPath,chSha256}. Путь и SHA-256 исходного OSD берутся из image узла.")]
        KinematicPathBody firstBody,
        [Description("Второе тело с другим nodeId.")] KinematicPathBody secondBody,
        [Description("От 1 до 256 объектов {адрес:позиция}. Пропущенные оси для каждой позы независимо берутся из home.")]
        JsonElement samples,
        [Description("Допуск вдоль оси проекции, мм.")] double toleranceMm = 0.001,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        if (samples.ValueKind != JsonValueKind.Array || samples.GetArrayLength() is < 1 or > 256 ||
            firstBody is null || secondBody is null || string.IsNullOrWhiteSpace(firstBody.NodeId) ||
            string.IsNullOrWhiteSpace(secondBody.NodeId) || firstBody.NodeId == secondBody.NodeId ||
            !double.IsFinite(toleranceMm) || toleranceMm <= 0 ||
            definition.ValueKind != JsonValueKind.Object ||
            (definition.TryGetProperty("nodes", out var nodes) && (nodes.ValueKind != JsonValueKind.Array ||
            nodes.GetArrayLength() > 512)))
            throw new McpException("KINEMATIC_PATH_INPUT");

        var tree = KinematicTree.ForPreview(definition);
        var byId = tree.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        KinematicNode Find(KinematicPathBody body) =>
            byId.TryGetValue(body.NodeId, out var node) && node.Image != null
                ? node : throw new McpException($"KINEMATIC_PATH_BODY_IMAGE: {body.NodeId}");
        var firstNode = Find(firstBody);
        var secondNode = Find(secondBody);
        if (tree.Equipment.IsInactive(firstNode.Id) || tree.Equipment.IsInactive(secondNode.Id))
            throw new McpException("KINEMATIC_PATH_BODY_INACTIVE");
        var normalization = tree.NativeSwiss ? new() : KinematicPoses.ImageTransforms(tree);
        double[] ToBase(KinematicPoses.Pose pose, KinematicPathBody body)
        {
            var matrix = tree.NativeSwiss ? pose.World : KinematicPoses.Multiply(pose.World, KinematicXml.Basis(pose.Node));
            if (body.DraftOsdSha256 == null && normalization.TryGetValue(pose.Node.Id, out var delta))
                matrix = KinematicPoses.Multiply(matrix, delta);
            if (!AssemblyTools.IsRigid(matrix)) throw new McpException("POSE_MATRIX");
            return matrix;
        }

        var frames = new List<SwissTools.ContactFrame>();
        foreach (var sample in samples.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sample.ValueKind != JsonValueKind.Object)
                throw new McpException($"KINEMATIC_PATH_SAMPLE: {frames.Count}");
            var pose = KinematicPoses.Solve(tree, sample).ToDictionary(frame => frame.Node.Id, StringComparer.Ordinal);
            frames.Add(new(ToBase(pose[firstNode.Id], firstBody), ToBase(pose[secondNode.Id], secondBody)));
        }

        var a = await LoadPathBody(firstNode.Image!, firstBody, normalization.GetValueOrDefault(firstNode.Id), cancellationToken);
        var b = await LoadPathBody(secondNode.Image!, secondBody, normalization.GetValueOrDefault(secondNode.Id), cancellationToken);
        static long PreparationCost(HullContact.Hull[] hulls) =>
            hulls.Sum(h => (long)h.Vertices.Length * h.Triangles.Length);
        if ((PreparationCost(a) + PreparationCost(b) + (long)a.Length * b.Length) * frames.Count > 30_000_000)
            throw new McpException("CH_CONTACT_LIMIT");
        long remainingWork = 80_000_000;
        var results = new List<object>(frames.Count);
        int? firstOverlap = null, firstWithinTolerance = null;
        for (int i = 0; i < frames.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = SwissTools.MeasureContactFrame(a, b, frames[i], toleranceMm, cancellationToken, ref remainingWork);
            if (result.Status == "overlap") firstOverlap ??= i;
            if (result.Status == "within_tolerance") firstWithinTolerance ??= i;
            results.Add(new { sampleIndex = i, result.Status, result.ProjectionMm,
                result.FirstHull, result.SecondHull, result.PairsTested, result.PairsSeparatedByBounds });
        }

        return new
        {
            schema = "mm.kinematic-path/1", tree.Name, units = "mm", angleUnits = "deg", toleranceMm,
            firstBody = new { firstBody.NodeId, osdSha256 = firstNode.Image!.Sha256, firstBody.DraftOsdSha256, firstBody.ChSha256, hullCount = a.Length },
            secondBody = new { secondBody.NodeId, osdSha256 = secondNode.Image!.Sha256, secondBody.DraftOsdSha256, secondBody.ChSha256, hullCount = b.Length },
            excludedByDefinition = KinematicPathExcluded(definition, byId, firstNode.Id, secondNode.Id),
            sampleCount = frames.Count, firstOverlapSample = firstOverlap, firstWithinToleranceSample = firstWithinTolerance, samples = results,
            sampledOnly = true, interpolated = false, camVerified = false, shapeMatchChecked = false, definitionBranchActivityChecked = true
        };
    });

    private static async Task<HullContact.Hull[]> LoadPathBody(KinematicImage image, KinematicPathBody body,
        double[]? normalization, CancellationToken token)
    {
        var osd = await Snapshot(image.Path, image.Sha256, token, limit: ChWorker.OsdLimit);
        if (body.DraftOsdSha256 != null)
        {
            if (normalization != null) osd = OsdRigid.Apply(osd, normalization, token);
            if (!string.Equals(Hash(osd), body.DraftOsdSha256, StringComparison.OrdinalIgnoreCase))
                throw new McpException("KINEMATIC_PATH_DRAFT_OSD_HASH: " + body.NodeId);
        }
        var matrix = SwissHulls.ValidateOsd(osd, token);
        var ch = await Snapshot(body.ChPath, body.ChSha256, token, ".ch", limit: ChWorker.ChLimit);
        var hulls = ChGeometry.Decode(ch, matrix, token);
        return hulls.Length > 0 ? hulls : throw new McpException("CH_CONTACT_GEOMETRY");
    }

    private static bool KinematicPathExcluded(JsonElement definition, Dictionary<string, KinematicNode> nodes,
        string first, string second)
    {
        if (!definition.TryGetProperty("collisionPairs", out var pairs))
            return false;
        foreach (var exclusion in pairs.EnumerateArray())
            if ((Contains(exclusion, "1", first) && Contains(exclusion, "2", second)) ||
                (Contains(exclusion, "1", second) && Contains(exclusion, "2", first)))
                return true;
        return false;

        bool Contains(JsonElement exclusion, string side, string id)
        {
            string target = exclusion.GetProperty("node" + side).GetString()!;
            if (id == target) return true;
            if (!exclusion.TryGetProperty("withChildren" + side, out var include) || !include.GetBoolean())
                return false;
            for (var parent = nodes[id].Parent; parent != null; parent = nodes[parent].Parent)
                if (parent == target) return true;
            return false;
        }
    }
}
