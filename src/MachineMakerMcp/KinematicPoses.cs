using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicPoses
{
    internal static object Preview(KinematicTree tree, JsonElement? positions, object? robotJointConversion = null,
        IReadOnlyDictionary<string, double>? coupledPositions = null)
    {
        var commands = new Dictionary<string, double>();
        var nodes = Solve(tree, positions).Select(pose =>
        {
            var (node, path, position, displacement, local, world) = pose;
            bool derived = coupledPositions?.ContainsKey(node.Id) == true;
            if (!derived && (node.Address ?? node.Drive?.OutputAddress) is { } address && position.HasValue)
                commands.Add(address, position.Value);
            return new
            {
                id = node.Id,
                parent = node.Parent,
                path,
                kind = node.Kind,
                address = derived ? null : node.Address,
                drive = node.Drive is { } drive ? new
                    { source = drive.Source, ratio = drive.Law == null ? (double?)drive.Ratio : null,
                      offset = drive.Law == null ? (double?)drive.Offset : null, rootId = drive.RootId,
                      law = drive.Law?.Definition, drive.OutputAddress, drive.XmlTolerance } : null,
                channel = node.Kind is "fixed" or "base" ? (int?)null : node.Channel,
                number = node.Number == 0 ? (int?)null : node.Number,
                spindleAxis = node.SpindleAxis,
                node.ToolAxis,
                node.ToolAxisValue,
                node.Priority,
                node.Order,
                active = !tree.Equipment.IsInactive(node.Id),
                control = position.HasValue ? node.Control : null,
                position,
                displacement,
                motionUnits = node.Kind switch { "linear" => "mm", "rotary" => "deg", _ => null },
                positionUnits = node.Stations.HasValue ? "index" : node.Kind switch
                    { "linear" => "mm", "rotary" => "deg", _ => null },
                coordinatesMm = new[] { world[3], world[7], world[11] },
                localMatrix = local,
                worldMatrix = world
            };
        }).ToArray();

        return new
        {
            name = tree.Name,
            group = tree.Group,
            scope = tree.NativeSwiss ? "swissAxisFrames" : "authoredTree",
            units = "mm",
            angleUnits = "deg",
            matrixLayout = "rowMajor",
            vectorConvention = "column",
            axisPositions = commands, robotJointConversion, coupledPositions,
            nodes
        };
    }

    internal sealed record Pose(KinematicNode Node, string Path, double? Position, double? Displacement,
        double[] Local, double[] World);

    internal static IEnumerable<Pose> Solve(KinematicTree tree, JsonElement? positions)
    {
        var axes = tree.Nodes.Where(node => node.Address != null)
            .ToDictionary(node => node.Address!, StringComparer.OrdinalIgnoreCase);
        var requested = ReadPositions(positions, axes);
        var byId = axes.Values.ToDictionary(n => n.Id);
        var frames = new Dictionary<string, (string Path, double[] World)>(StringComparer.Ordinal);
        foreach (var node in tree.Nodes)
        {
            double? position = null;
            double? displacement = null;
            if (node.IsMotion)
            {
                var axis = node.Drive is { } drive ? byId[drive.RootId] : node;
                double command = requested.GetValueOrDefault(axis.Address!, axis.Home);
                position = node.Drive?.Position(command) ?? command;
                displacement = node.Displacement(command);
                if (!double.IsFinite(position.Value))
                    throw new McpException($"Position for '{node.Id}' exceeds the numeric range.");
            }
            var local = JointMatrix(node, displacement ?? 0, tree.NativeSwiss);
            var path = node.Id;
            var world = local;
            if (node.Parent is not null)
            {
                var parent = frames[node.Parent];
                path = $"{parent.Path}/{node.Id}";
                world = Multiply(parent.World, local);
            }

            if (world.Any(value => !double.IsFinite(value)) ||
                (displacement.HasValue && !double.IsFinite(displacement.Value)))
                throw new McpException($"Transform for node '{path}' exceeds the numeric range.");

            frames.Add(node.Id, (path, world));
            yield return new(node, path, position, displacement, local, world);
        }
    }

    internal static Dictionary<string, double> ReadPositions(
        JsonElement? positions, Dictionary<string, KinematicNode> axes)
    {
        var result = new Dictionary<string, double>(axes.Comparer);
        if (positions is not { } input || input.ValueKind == JsonValueKind.Null)
            return result;
        if (input.ValueKind != JsonValueKind.Object)
            throw new McpException("positions must be an object keyed by motion address.");

        foreach (var property in input.EnumerateObject())
        {
            if (!axes.TryGetValue(property.Name, out var axis))
                throw new McpException($"Unknown motion address '{property.Name}' in positions.");
            if (result.ContainsKey(property.Name))
                throw new McpException($"Duplicate motion address '{property.Name}' in positions.");
            if (property.Value.ValueKind != JsonValueKind.Number ||
                !property.Value.TryGetDouble(out double value) || !double.IsFinite(value))
                throw new McpException($"Position for '{property.Name}' must be a finite number.");
            if (axis.Stations.HasValue && value != Math.Truncate(value))
                throw new McpException($"Position for '{property.Name}' must be an integer station index.");
            if (value < axis.Min || value > axis.Max)
                throw new McpException(FormattableString.Invariant(
                    $"Position {value} for '{property.Name}' is outside [{axis.Min}, {axis.Max}]."));
            result.Add(property.Name, value);
        }
        return result;
    }

    // OSD geometry exported in machine coordinates must be expressed in its
    // owner's frame before the XML-specific joint basis is applied.
    internal static Dictionary<string, double[]> ImageTransforms(KinematicTree tree)
    {
        var transforms = new Dictionary<string, double[]>(StringComparer.Ordinal);
        foreach (var frame in new[] { "machineDesign", "machineHome" })
        {
            if (!tree.Nodes.Any(n => n.Image?.Frame == frame)) continue;
            var world = new Dictionary<string, double[]>(StringComparer.Ordinal);
            foreach (var node in tree.Nodes)
            {
                var local = LocalMatrix(node, frame == "machineHome" ? node.Displacement(node.Drive?.RootHome ?? node.Home) : 0);
                var pose = node.Parent is null ? local : Multiply(world[node.Parent], local);
                world.Add(node.Id, pose);
                if (node.Image?.Frame != frame) continue;

                // Inverse of [R,t] is [transpose(R), -transpose(R)*t].
                double[] inverse =
                [
                    pose[0], pose[4], pose[8], 0,
                    pose[1], pose[5], pose[9], 0,
                    pose[2], pose[6], pose[10], 0,
                    0, 0, 0, 1
                ];
                for (int i = 0; i < 12; i += 4)
                    inverse[i + 3] = -(inverse[i]*pose[3] + inverse[i+1]*pose[7] + inverse[i+2]*pose[11]);
                transforms.Add(node.Id, Multiply(KinematicXml.InverseBasis(node), inverse));
            }
        }
        foreach (var node in tree.Nodes)
            if (node.Image?.Frame == "local" && node.Kind == "rotary" && node.Direction is not [0, 0, 1])
                transforms.Add(node.Id, KinematicXml.InverseBasis(node));
        return transforms;
    }

    internal static double[] JointMatrix(KinematicNode node, double displacement, bool nativeSwiss)
    {
        var local = LocalMatrix(node, displacement);
        return nativeSwiss && node.Id == "AxisB" ? Multiply(local, KinematicXml.Basis(node)) : local;
    }

    private static double[] LocalMatrix(KinematicNode node, double displacement)
    {
        var origin = node.Origin;
        if (node.Kind == "rotary")
        {
            var axis = node.Direction;
            double x = axis[0], y = axis[1], z = axis[2];
            double radians = Math.IEEERemainder(displacement, 360) * (Math.PI / 180);
            var (sin, cos) = Math.SinCos(radians);
            double complement = 1 - cos;
            return
            [
                cos + x * x * complement, x * y * complement - z * sin, x * z * complement + y * sin, origin[0],
                y * x * complement + z * sin, cos + y * y * complement, y * z * complement - x * sin, origin[1],
                z * x * complement - y * sin, z * y * complement + x * sin, cos + z * z * complement, origin[2],
                0, 0, 0, 1
            ];
        }

        double tx = origin[0], ty = origin[1], tz = origin[2];
        if (node.Kind == "linear")
        {
            tx += node.Direction[0] * displacement;
            ty += node.Direction[1] * displacement;
            tz += node.Direction[2] * displacement;
        }
        var frame = Orientation(node);
        frame[3] = tx;
        frame[7] = ty;
        frame[11] = tz;
        return frame;
    }

    internal static double[] Orientation(KinematicNode node)
    {
        static (double, double) Pair(double deg) => Math.SinCos(Math.IEEERemainder(deg, 360) * (Math.PI / 180));
        var (sx, cx) = Pair(node.Rotation[0]);
        var (sy, cy) = Pair(node.Rotation[1]);
        var (sz, cz) = Pair(node.Rotation[2]);
        return
        [
            cz*cy, cz*sy*sx - sz*cx, cz*sy*cx + sz*sx, 0,
            sz*cy, sz*sy*sx + cz*cx, sz*sy*cx - cz*sx, 0,
            -sy,   cy*sx,            cy*cx,            0,
            0, 0, 0, 1
        ];
    }

    internal static double[] Multiply(double[] left, double[] right)
    {
        var product = new double[16];
        for (int row = 0; row < 4; row++)
        {
            for (int column = 0; column < 4; column++)
            {
                for (int k = 0; k < 4; k++)
                    product[row * 4 + column] += left[row * 4 + k] * right[k * 4 + column];
            }
        }
        return product;
    }
}
