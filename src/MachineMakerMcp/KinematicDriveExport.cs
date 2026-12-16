using ModelContextProtocol;

namespace MachineMakerMcp;

// The schema exposes a common axis parameter and a constant Scale.
internal static class KinematicDriveExport
{
    internal static KinematicTree Expand(KinematicTree tree,
        IDictionary<string, KinematicHarmonicApproximation>? approximations = null, bool approximationsOnly = false)
    {
        if (!tree.Nodes.Any(n => approximationsOnly ? n.Drive?.XmlTolerance != null : n.Drive?.Nonlinear == true))
            return tree;
        var ids = tree.Nodes.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byId = tree.Nodes.ToDictionary(n => n.Id);
        var nodes = new List<KinematicNode>();
        var depths = new Dictionary<string, int>();
        var descendantDepths = new Dictionary<string, int>();
        foreach (var node in tree.Nodes.Reverse())
        {
            if (node.Parent is { } parent)
                descendantDepths[parent] = Math.Max(descendantDepths.GetValueOrDefault(parent),
                    1 + descendantDepths.GetValueOrDefault(node.Id));
        }
        void Add(KinematicNode node)
        {
            int depth = node.Parent == null ? 0 : depths[node.Parent] + 1;
            if (depth > 128) throw new McpException("KINEMATIC_DRIVE_XML_DEPTH: " + node.Id);
            depths.Add(node.Id, depth);
            nodes.Add(node);
        }

        foreach (var node in tree.Nodes)
        {
            if (node.Drive is not { Nonlinear: true } drive ||
                approximationsOnly && drive.XmlTolerance == null && !HasDirectSine(node, drive))
            {
                Add(node);
                continue;
            }
            if (drive.OutputAddress is { } address)
            {
                Add(node with { Drive = null, Address = address, ParameterId = node.Id + "Pos",
                    ShortestPath = node.Kind == "rotary" ? false : null });
                continue;
            }

            var root = byId[drive.RootId];
            int depth = depths[node.Parent!] + 1 + descendantDepths.GetValueOrDefault(node.Id);
            if (node.Kind == "rotary" && drive.XmlTolerance is { } angleTolerance)
            {
                var approximation = KinematicRotary.Fit(node, root, angleTolerance, Math.Max(0, 128 - depth));
                approximations?.Add(node.Id, approximation);
                string jointParent = node.Parent!;
                for (int i = 0; i < approximation.RotaryJoints.Length; i++)
                {
                    var joint = approximation.RotaryJoints[i];
                    string id = ReserveJointId(node.Id, "Rotary", i + 1);
                    var rotation = MakeRotation(root, joint.Scale);
                    Add(node with
                    {
                        Id = id, Parent = jointParent, Drive = rotation, Direction = joint.Direction,
                        Origin = i == 0 ? node.Origin : [0, 0, 0],
                        OriginExpressions = i == 0 ? node.OriginExpressions : null,
                        Image = null, Home = joint.Scale * root.Home, Design = joint.Scale * root.Design
                    });
                    jointParent = id;
                }
                // All rotations share the authored pivot. The final fixed frame
                // keeps the original ID, the geometry and the children's axes.
                Add(node with
                {
                    Parent = jointParent, Kind = "fixed", Drive = null, ParameterId = null, Home = 0, Design = 0,
                    Origin = approximation.RotaryJoints.Length == 0 ? node.Origin : [0, 0, 0],
                    OriginExpressions = approximation.RotaryJoints.Length == 0 ? node.OriginExpressions : null
                });
                continue;
            }
            KinematicHarmonic[] harmonics;
            if (drive.XmlTolerance == null && HasDirectSine(node, drive))
            {
                var law = drive.Law!;
                double frequency = law.Frequency * (drive.Previous?.RootRatio ?? 1);
                double phase = law.AngleAt(byId[drive.Source].Design) / 180;
                double amplitude = law.Amplitude;
                if (law.Frequency == 0 || amplitude == 0)
                    harmonics = [];
                else if (!float.IsFinite((float)(2 * frequency)) || (float)frequency == 0 ||
                    !float.IsFinite((float)amplitude) || (float)(amplitude / 2) == 0)
                    throw new McpException("KINEMATIC_DRIVE_XML_RANGE: " + node.Id);
                else
                    harmonics = [new(frequency, amplitude * double.CosPi(phase), amplitude * double.SinPi(phase))];
            }
            else if (node.Kind == "linear" && drive.XmlTolerance is { } tolerance)
            {
                int capacity = Math.Max(0, (128 - depth) / 3);
                var approximation = KinematicHarmonics.Fit(node, root, tolerance, capacity);
                harmonics = approximation.Harmonics;
                approximations?.Add(node.Id, approximation);
            }
            else
                throw new McpException("KINEMATIC_DRIVE_XML_UNSUPPORTED: " + node.Id +
                    ". For autonomous approximate motion specify drive.xmlTolerance in mm for a linear follower " +
                    "or degrees for a rotary follower. " +
                    "For externally coordinated motion specify drive.outputAddress.");

            // With d the slide direction, r perpendicular to it and n = r cross d,
            // Rn(t) v1 + Rn(-t) v2 - (v1 + v2) = A d [sin(phase+t) - sin(phase)].
            // The final rotation restores the original orientation of the entire subtree.
            double[] d = node.Direction;
            double length = double.Hypot(d[0], d[1]);
            double[] r = length == 0 ? [1,0,0] : [d[1] / length, -d[0] / length, 0];
            double[] normal = [r[1] * d[2], -r[0] * d[2], r[0] * d[1] - r[1] * d[0]];
            string parent = node.Parent!;
            void Joint(int index, double scale, double[] origin)
            {
                string id = ReserveJointId(node.Id, "Crank", index);
                // The editor reads Scale as a magnitude. Use the actual axis direction
                // to encode the counter-rotation, including negative frequencies.
                double[] direction = scale < 0 ? normal.Select(x => -x).ToArray() : normal;
                scale = Math.Abs(scale);
                var rotation = MakeRotation(root, scale);
                var originOffset = index == 1 && node.OriginExpressions != null
                    ? Enumerable.Range(0, 3).Select(i => (node.OriginOffset?[i] ?? 0) + (origin[i] - node.Origin[i])).ToArray()
                    : null;
                Add(node with { Id = id, Parent = parent, Kind = "rotary", Drive = rotation,
                    Direction = direction, Origin = origin, OriginExpressions = index == 1 ? node.OriginExpressions : null,
                    OriginOffset = originOffset,
                    Home = scale * root.Home, Design = scale * root.Design, Image = null });
                parent = id;
            }
            double[] origin = node.Origin;
            for (int i = 0; i < harmonics.Length; i++)
            {
                var harmonic = harmonics[i];
                double[] Arm(double sign) => Enumerable.Range(0, 3)
                    .Select(j => (harmonic.Cosine * d[j] + sign * harmonic.Sine * r[j]) / 2).ToArray();
                Joint(3 * i + 1, harmonic.Frequency, origin);
                Joint(3 * i + 2, -2 * harmonic.Frequency, Arm(1));
                Joint(3 * i + 3, harmonic.Frequency, Arm(-1));
                origin = d.Select(component => -harmonic.Cosine * component).ToArray();
            }
            Add(node with { Parent = parent, Kind = "fixed", Drive = null, ParameterId = null,
                Origin = origin, OriginExpressions = harmonics.Length == 0 ? node.OriginExpressions : null,
                Home = 0, Design = 0 });
        }
        return tree with { Nodes = nodes.ToArray() };

        string ReserveJointId(string owner, string type, int index)
        {
            string id = owner + type + index;
            KinematicTree.CheckId(id, owner);
            if (!ids.Add(id) || ids.Contains(id + "OriginFrame"))
                throw new McpException("KINEMATIC_DRIVE_XML_ID: " + id);
            return id;
        }
    }

    private static KinematicDrive MakeRotation(KinematicNode root, double scale) => new(root.Id, scale, 0)
    {
        RootId = root.Id, RootRatio = scale, RootHome = root.Home, RootDesign = root.Design,
        SpeedFactor = scale
    };

    internal static Dictionary<string, double[]> ImageTransforms(KinematicTree authored, KinematicTree expanded)
    {
        var transforms = KinematicPoses.ImageTransforms(authored);
        var fixedIds = expanded.Nodes.Where(n => n.Kind == "fixed").Select(n => n.Id).ToHashSet();
        foreach (var node in authored.Nodes)
        {
            if (node.Kind != "rotary" || node.Image == null || !fixedIds.Contains(node.Id)) continue;
            if (node.Image.Frame == "local")
                transforms.Remove(node.Id);
            else if (transforms.TryGetValue(node.Id, out var transform))
                transforms[node.Id] = KinematicPoses.Multiply(KinematicXml.Basis(node), transform);
        }
        return transforms;
    }

    private static bool HasDirectSine(KinematicNode node, KinematicDrive drive) =>
        node.Kind == "linear" && drive.OutputAddress == null && drive.Law?.IsSine == true &&
        drive.Previous?.Nonlinear != true;
}
