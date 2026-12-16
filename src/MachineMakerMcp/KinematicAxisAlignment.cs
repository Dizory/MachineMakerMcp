using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "align_kinematic_axis", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Задать центр и положительное направление оси по двум опорам в мировом пространстве " +
        "с сохранением мировых рам потомков и размещения OSD в проектной позе design.")]
    public static Task<string> AlignKinematicAxis(
        [Description("Явное definition с nodes, без наследуемого шаблона.")] JsonElement definition,
        [Description("ID независимой линейной или поворотной оси.")] string axisId,
        [Description("Мировая точка нового начала оси в мм.")] double[] origin,
        [Description("Отдельная мировая точка вдоль нового положительного геометрического направления в мм.")] double[] positivePoint,
        CancellationToken cancellationToken = default) =>
        Run(cancellationToken, () => KinematicAxisAlignment.Align(definition, axisId, origin, positivePoint, cancellationToken));
}

internal static class KinematicAxisAlignment
{
    private const double MatrixTolerance = 1e-8;

    internal static async Task<object> Align(JsonElement input, string id, double[] origin, double[] positivePoint,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ValidatePoint(origin, "origin");
        ValidatePoint(positivePoint, "positivePoint");
        double[] worldDirection = [positivePoint[0] - origin[0], positivePoint[1] - origin[1], positivePoint[2] - origin[2]];
        double separation = Length(worldDirection);
        if (separation <= 1e-8) throw Error("support points must be distinct");
        worldDirection = worldDirection.Select(value => value / separation).ToArray();

        var tree = KinematicTree.Parse(input);
        var axis = tree.Nodes.SingleOrDefault(node => node.Id == id);
        if (axis == null || !axis.IsMotion || axis.Drive != null || tree.Equipment.IsInactive(id))
            throw Error("axisId must identify an active independent linear or rotary axis");
        _ = KinematicTree.ForPreview(input, out var originalXml);
        var before = DesignFrames(tree);
        var parent = before[axis.Parent!];
        var parentInverse = MillingGeometryKinematics.Inverse(parent);
        double[] localOrigin = Apply(parentInverse, origin, point: true);
        double[] localDirection = Apply(parentInverse, worldDirection, point: false);
        double[] shift = [axis.Origin[0] - localOrigin[0], axis.Origin[1] - localOrigin[1], axis.Origin[2] - localOrigin[2]];
        bool moved = Length(shift) > MatrixTolerance;

        var definition = JsonNode.Parse(input.GetRawText())!.AsObject();
        var editable = definition["nodes"]!.AsArray().Select(node => node!.AsObject())
            .ToDictionary(node => node["id"]!.GetValue<string>(), StringComparer.Ordinal);
        bool rotaryBasisChanges = axis.Kind == "rotary" &&
            axis.Direction.Where((value, i) => Math.Abs(value - localDirection[i]) > MatrixTolerance).Any();
        var compensatedOrigins = new List<string>();
        if (moved) ChangeOrigin(axis, localOrigin, shift.Select(value => -value).ToArray());
        editable[id]["direction"] = JsonSerializer.SerializeToNode(localDirection);

        var subtree = new HashSet<string>(StringComparer.Ordinal) { id };
        foreach (var node in tree.Nodes)
        {
            if (node.Parent is not { } owner || !subtree.Contains(owner)) continue;
            subtree.Add(node.Id);
            if (moved && owner == id)
                ChangeOrigin(node, [node.Origin[0] + shift[0], node.Origin[1] + shift[1], node.Origin[2] + shift[2]], shift);
        }
        var alignedInput = JsonSerializer.SerializeToElement(definition);
        var compiled = KinematicTree.ForPreview(alignedInput);
        var after = DesignFrames(compiled);
        var compensatedLatheConnectors = new List<string>();
        string? originG54Frame = null;
        if (moved || rotaryBasisChanges)
        {
            var alignedAxis = compiled.Nodes.Single(node => node.Id == id);
            var oldFrame = KinematicPoses.Multiply(before[id], KinematicXml.Basis(axis));
            var newFrame = KinematicPoses.Multiply(after[id], KinematicXml.Basis(alignedAxis));
            var localCompensation = KinematicPoses.Multiply(MillingGeometryKinematics.Inverse(newFrame), oldFrame);
            if (definition["drawingDimensions"] is JsonArray dimensions)
                foreach (var dimension in dimensions)
                foreach (string endpoint in new[] { "first", "second" })
                {
                    if (dimension?[endpoint] is not JsonObject point || point["node"]?.GetValue<string>() != id) continue;
                    var local = point["local"]!.Deserialize<double[]>()!;
                    point["local"] = JsonSerializer.SerializeToNode(Apply(localCompensation, local, point: true));
                }
            if (definition["latheConnectors"] is JsonArray connectors)
                foreach (var connector in connectors.OfType<JsonObject>())
                {
                    if (!NamesAxis(connector["owner"]?.GetValue<string>(), id)) continue;
                    // Mounted entries refer to a real equipment child, whose world frame is
                    // already preserved by the same compensation as the other descendants.
                    if (connector.ContainsKey("selector")) continue;
                    var rotation = connector["rotation"]?.Deserialize<double[]>() ?? [0, 0, 0];
                    var translation = connector["origin"]?.Deserialize<double[]>() ?? [0, 0, 0];
                    var local = KinematicPoses.JointMatrix(axis with
                        { Kind = "fixed", Rotation = rotation, Origin = translation }, 0, false);
                    var compensated = KinematicPoses.Multiply(localCompensation, local);
                    connector["origin"] = JsonSerializer.SerializeToNode(Translation(compensated));
                    connector["rotation"] = JsonSerializer.SerializeToNode(KinematicSolveBake.Euler(compensated));
                    compensatedLatheConnectors.Add(connector["id"]!.GetValue<string>());
                }
            if (definition["submachines"] is JsonArray channels)
            {
                var references = channels.OfType<JsonObject>()
                    .Where(channel => NamesAxis(channel["originG54BaseNode"]?.GetValue<string>(), id)).ToArray();
                if (references.Length > 0)
                {
                    // The fixed node is authored in the tree basis, before the exporter's
                    // conversion to the parent rotary joint's native basis.
                    var frame = KinematicPoses.Multiply(KinematicXml.Basis(alignedAxis), localCompensation);
                    var used = editable.Keys.Concat(originalXml.Descendants("SCType").Select(KinematicCollisions.Id))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    int suffix = 0;
                    do originG54Frame = "AlignmentG54" + ++suffix; while (!used.Add(originG54Frame));
                    definition["nodes"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
                    {
                        id = originG54Frame, parent = id, kind = "fixed",
                        origin = Translation(frame), rotation = KinematicSolveBake.Euler(frame)
                    }));
                    foreach (var channel in references) channel["originG54BaseNode"] = originG54Frame;
                    var checkedTree = KinematicTree.ForPreview(JsonSerializer.SerializeToElement(definition));
                    if (Residual(oldFrame, DesignFrames(checkedTree)[originG54Frame]) > MatrixTolerance)
                        throw Error("channel origin frame compensation exceeds numeric tolerance");
                }
            }
        }

        double maxFrameResidual = subtree.Where(node => node != id).Select(node => Residual(before[node], after[node]))
            .DefaultIfEmpty().Max();
        if (maxFrameResidual > MatrixTolerance) throw Error("descendant frame compensation exceeds numeric tolerance");
        if (Length([after[id][3] - origin[0], after[id][7] - origin[1], after[id][11] - origin[2]]) > MatrixTolerance)
            throw Error("requested world origin cannot be represented within numeric tolerance");

        var oldImages = KinematicPoses.ImageTransforms(tree);
        var newImages = KinematicPoses.ImageTransforms(compiled);
        var rewritten = new List<string>();
        StepImageDirectory? output = null;
        try
        {
            foreach (var node in tree.Nodes.Where(node => subtree.Contains(node.Id) && node.Image != null))
            {
                token.ThrowIfCancellationRequested();
                var image = node.Image!;
                var aligned = compiled.Nodes.Single(candidate => candidate.Id == node.Id);
                var oldMap = ImageMap(node, before, oldImages);
                var newMap = ImageMap(aligned, after, newImages);
                if (Residual(oldMap, newMap) <= MatrixTolerance) continue;
                var delta = KinematicPoses.Multiply(MillingGeometryKinematics.Inverse(newMap), oldMap);
                var source = await OsdTools.Snapshot(image.Path, image.Sha256, token);
                var bytes = OsdRigid.Apply(source, delta, token);
                output ??= StepImageDirectory.Create(facets: true);
                string filename = FormattableString.Invariant($"aligned-{rewritten.Count + 1}.osd");
                string sha256 = OsdTools.Hash(bytes);
                output.Write(filename, bytes, sha256);
                var binding = editable[node.Id]["image"]!.AsObject();
                binding["path"] = Path.Combine(output.Path, filename);
                binding["sha256"] = sha256;
                rewritten.Add(node.Id);
            }

            var result = JsonSerializer.SerializeToElement(definition);
            _ = KinematicTree.ForPreview(result);
            token.ThrowIfCancellationRequested();
            return new
            {
                schema = "mm.kinematic-axis-alignment/1", axisId = id, referencePose = "design",
                worldOrigin = new[] { after[id][3], after[id][7], after[id][11] }, worldDirection,
                localOrigin = moved ? localOrigin : axis.Origin,
                localDirection, supportDistanceMm = separation,
                preservedDescendantCount = subtree.Count - 1, maxFrameResidual, rewrittenImages = rewritten,
                compensatedOrigins, compensatedLatheConnectors, originG54Frame,
                preservedDrivenAxes = tree.Nodes.Where(node => node.Drive != null && subtree.Contains(node.Id))
                    .Select(node => node.Id).ToArray(),
                draftArguments = new { definition = result }
            };
        }
        catch
        {
            output?.Cleanup();
            throw;
        }

        void ChangeOrigin(KinematicNode node, double[] value, double[] delta)
        {
            if (node.OriginExpressions != null)
            {
                var existing = node.OriginOffset ?? [0, 0, 0];
                editable[node.Id]["originOffset"] = JsonSerializer.SerializeToNode(
                    existing.Select((component, i) => component + delta[i]).ToArray());
                compensatedOrigins.Add(node.Id);
            }
            else editable[node.Id]["origin"] = JsonSerializer.SerializeToNode(value);
        }
    }

    private static double[] Translation(double[] matrix) => [matrix[3], matrix[7], matrix[11]];

    private static bool NamesAxis(string? value, string id) =>
        value?.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Equals(id, StringComparison.OrdinalIgnoreCase) == true;

    private static Dictionary<string, double[]> DesignFrames(KinematicTree tree)
    {
        var design = tree.Nodes.Where(node => node.Address != null)
            .ToDictionary(node => node.Address!, node => node.Design);
        return KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(design))
            .ToDictionary(pose => pose.Node.Id, pose => pose.World);
    }

    private static double[] ImageMap(KinematicNode node, Dictionary<string, double[]> world,
        Dictionary<string, double[]> normalization) =>
        normalization.TryGetValue(node.Id, out var matrix)
            ? KinematicPoses.Multiply(world[node.Id], KinematicPoses.Multiply(KinematicXml.Basis(node), matrix))
            : world[node.Id];

    private static void ValidatePoint(double[] point, string name)
    {
        if (point is not { Length: 3 } || point.Any(value => !float.IsFinite((float)value)))
            throw Error(name + " requires three finite coordinates in the XML range");
    }

    private static double[] Apply(double[] matrix, double[] value, bool point) =>
        Enumerable.Range(0, 3).Select(i =>
        {
            int row = 4 * i;
            return matrix[row] * value[0] + matrix[row + 1] * value[1] + matrix[row + 2] * value[2] +
                (point ? matrix[row + 3] : 0);
        }).ToArray();

    private static double Length(double[] value) => double.Hypot(double.Hypot(value[0], value[1]), value[2]);

    private static double Residual(double[] a, double[] b) =>
        a.Select((value, i) => Math.Abs(value - b[i])).Max();

    private static McpException Error(string reason) => new("KINEMATIC_AXIS_ALIGNMENT: " + reason);
}
