using System.Numerics;
using ModelContextProtocol;

namespace MachineMakerMcp;

// The schema exposes a common axis parameter and a constant Scale.
internal static partial class KinematicDriveExport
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
            if (TryNativeAffine(node, root, out double scale))
            {
                Add(scale == 0
                    ? node with { Kind = "fixed", Drive = null, ParameterId = null, Home = 0, Design = 0 }
                    : node with
                    {
                        Drive = MakeRotation(root, scale) with
                        {
                            RootOffset = Math.FusedMultiplyAdd(-scale, root.Design, node.Design),
                            Minimum = drive.Minimum, Maximum = drive.Maximum, SpeedFactor = Math.Abs(scale)
                        }
                    });
                continue;
            }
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
            double linearScale = 0;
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
            else if (drive.XmlTolerance == null && node.Kind == "linear" &&
                TryNativeExpression(drive, root, byId[drive.Source], out harmonics, out linearScale))
            {
                if (harmonics.Length > Math.Max(0, (128 - depth) / 3))
                    throw new McpException("KINEMATIC_DRIVE_XML_DEPTH: " + node.Id);
            }
            else if (node.Kind == "linear" && drive.XmlTolerance is { } tolerance)
            {
                int capacity = Math.Max(0, (128 - depth) / 3);
                // Removing a native linear component before fitting leaves fewer
                // harmonics for mildly curved sampled trajectories.
                double baseline = drive.Law is { IsTable: true } && root.Max > root.Min
                    ? (float)((drive.Position(root.Max) - drive.Position(root.Min)) / (root.Max - root.Min))
                    : 0;
                KinematicHarmonicApproximation approximation;
                try
                {
                    approximation = KinematicHarmonics.Fit(node, root, tolerance, capacity);
                }
                catch (McpException ex) when (double.IsFinite(baseline) && baseline != 0 &&
                    double.IsFinite(baseline * root.Min) && double.IsFinite(baseline * root.Max) &&
                    ex.Message.StartsWith("KINEMATIC_DRIVE_XML_APPROXIMATION:", StringComparison.Ordinal))
                {
                    approximation = KinematicHarmonics.Fit(node, root, tolerance, capacity, baseline);
                    linearScale = baseline;
                }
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
            var relocated = node with
            {
                Parent = parent, Origin = origin,
                OriginExpressions = harmonics.Length == 0 ? node.OriginExpressions : null
            };
            Add(linearScale == 0
                ? relocated with { Kind = "fixed", Drive = null, ParameterId = null, Home = 0, Design = 0 }
                : relocated with
                {
                    Home = linearScale * root.Home, Design = linearScale * root.Design,
                    Drive = MakeRotation(root, linearScale) with
                    {
                        Minimum = Math.Min(linearScale * root.Min, linearScale * root.Max),
                        Maximum = Math.Max(linearScale * root.Min, linearScale * root.Max),
                        SpeedFactor = Math.Abs(linearScale)
                    }
                });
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

    internal static bool TryNativeAffine(KinematicNode node, KinematicNode root, out double scale)
    {
        scale = 0;
        if (node.Drive is not { Nonlinear: true } drive || !TrySlope(drive, out var exact, out double rounding) ||
            !exact.Denominator.IsPowerOfTwo)
            return false;

        // Native Scale is a single-precision value. An exact law still needs
        // the existing approximation route if Scale would round.
        scale = Math.ScaleB((double)exact.Numerator, -(int)(exact.Denominator.GetBitLength() - 1));
        return float.IsFinite((float)scale) && (double)(float)scale == scale &&
            KinematicLaw.BinarySlope(scale) == exact &&
            (scale == 0 || double.IsFinite(Math.FusedMultiplyAdd(-scale, root.Design, node.Design)) &&
                PreservesTravel(scale, rounding));

        bool PreservesTravel(double factor, double evaluationRounding)
        {
            // The authored displacement subtracts two evaluated coordinates. A
            // large offset can erase motion long before Scale itself rounds.
            double travel = Math.Abs(factor) * (root.Max - root.Min);
            const double maximumRelativeLoss = 1e-8;
            return 2 * evaluationRounding <= travel * maximumRelativeLoss;
        }

        bool TrySlope(KinematicDrive stage, out (BigInteger Numerator, BigInteger Denominator) slope, out double rounding)
        {
            slope = (0, 1);
            rounding = 0;
            if (stage.OutputAddress != null || stage.XmlTolerance != null)
                return false;
            if (!stage.Nonlinear)
            {
                slope = KinematicLaw.BinarySlope(stage.RootRatio);
                rounding = AffineRounding(stage.RootRatio, stage.RootOffset, root.Min, root.Max);
                return true;
            }

            var previous = stage.Previous;
            double min = previous?.Minimum ?? root.Min, max = previous?.Maximum ?? root.Max;
            var local = KinematicLaw.BinarySlope(stage.Ratio);
            if (stage.Law is { } law && !law.TryAffineSlope(min, max, out local))
                return false;
            if (local.Numerator.IsZero)
                return true;

            var upstream = (Numerator: BigInteger.One, Denominator: BigInteger.One);
            double previousRounding = 0;
            if (previous != null && !TrySlope(previous, out upstream, out previousRounding))
                return false;
            slope = KinematicLaw.Reduce(local.Numerator * upstream.Numerator,
                local.Denominator * upstream.Denominator);
            double localRounding = stage.Law?.AffineEvaluationRounding(min, max) ??
                AffineRounding(stage.Ratio, stage.Offset, min, max);
            double localSlope = stage.Law?.MaxSlope(min, max) ?? Math.Abs(stage.Ratio);
            rounding = Math.FusedMultiplyAdd(localSlope, previousRounding, localRounding);
            return true;
        }
    }

    private static double AffineRounding(double ratio, double offset, double min, double max) =>
        Math.FusedMultiplyAdd(Math.Abs(ratio), Math.ScaleB(Math.Max(Math.Abs(min), Math.Abs(max)), -45),
            Math.ScaleB(Math.Abs(offset), -45));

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
