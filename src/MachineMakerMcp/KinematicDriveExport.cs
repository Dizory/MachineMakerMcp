using ModelContextProtocol;

namespace MachineMakerMcp;

// The schema exposes a common axis parameter and a constant Scale. Never serialize
// a sampled or polynomial law as a constant ratio. An explicit output address
// creates an independent axis that requires external synchronized coordinates.
internal static class KinematicDriveExport
{
    internal static KinematicTree Expand(KinematicTree tree)
    {
        if (!tree.Nodes.Any(n => n.Drive?.Nonlinear == true)) return tree;
        var ids = tree.Nodes.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byId = tree.Nodes.ToDictionary(n => n.Id);
        var nodes = new List<KinematicNode>();
        var depths = new Dictionary<string, int>();
        void Add(KinematicNode node)
        {
            int depth = node.Parent == null ? 0 : depths[node.Parent] + 1;
            if (depth > 128) throw new McpException("KINEMATIC_DRIVE_XML_DEPTH: " + node.Id);
            depths.Add(node.Id, depth);
            nodes.Add(node);
        }

        foreach (var node in tree.Nodes)
        {
            if (node.Drive is not { Nonlinear: true } drive) { Add(node); continue; }
            if (drive.OutputAddress is { } address)
            {
                Add(node with { Drive = null, Address = address, ParameterId = node.Id + "Pos",
                    ShortestPath = node.Kind == "rotary" ? false : null });
                continue;
            }

            var root = byId[drive.RootId];
            if (node.Kind != "linear" || root.Kind != "rotary" || drive.Law is not { IsSine: true } law ||
                drive.Previous?.Nonlinear == true)
                throw new McpException("KINEMATIC_DRIVE_XML_UNSUPPORTED: " + node.Id +
                    ". For externally coordinated motion specify drive.outputAddress. The XML alone cannot evaluate this law.");

            double frequency = law.Frequency * (drive.Previous?.RootRatio ?? 1);
            double phase = law.AngleAt(byId[drive.Source].Design) / 180;
            double amplitude = law.Amplitude;
            if (!float.IsFinite((float)(2 * frequency)) || (float)frequency == 0 ||
                !float.IsFinite((float)amplitude) || (float)(amplitude / 2) == 0)
                throw new McpException("KINEMATIC_DRIVE_XML_RANGE: " + node.Id);

            // With d the slide direction, r perpendicular to it and n = r cross d,
            // Rn(t) v1 + Rn(-t) v2 - (v1 + v2) = A d [sin(phase+t) - sin(phase)].
            // The final rotation restores the original orientation of the entire subtree.
            double[] d = node.Direction;
            double length = double.Hypot(d[0], d[1]);
            double[] r = length == 0 ? [1,0,0] : [d[1] / length, -d[0] / length, 0];
            double[] normal = [r[1] * d[2], -r[0] * d[2], r[0] * d[1] - r[1] * d[0]];
            double s = amplitude * double.SinPi(phase), c = amplitude * double.CosPi(phase);
            double[] Arm(double sign) => Enumerable.Range(0, 3).Select(i => (s * d[i] + sign * c * r[i]) / 2).ToArray();
            string parent = node.Parent!;
            void Joint(int index, double scale, double[] origin)
            {
                string id = node.Id + "Crank" + index;
                KinematicTree.CheckId(id, node.Id);
                if (!ids.Add(id) || ids.Contains(id + "OriginFrame"))
                    throw new McpException("KINEMATIC_DRIVE_XML_ID: " + id);
                // The editor reads Scale as a magnitude. Use the actual axis direction
                // to encode the counter-rotation, including negative frequencies.
                double[] direction = scale < 0 ? normal.Select(x => -x).ToArray() : normal;
                scale = Math.Abs(scale);
                var rotation = new KinematicDrive(root.Id, scale, 0)
                {
                    RootId = root.Id, RootRatio = scale, RootHome = root.Home, RootDesign = root.Design,
                    SpeedFactor = Math.Abs(scale)
                };
                Add(node with { Id = id, Parent = parent, Kind = "rotary", Drive = rotation,
                    Direction = direction, Origin = origin, OriginExpressions = index == 1 ? node.OriginExpressions : null,
                    Home = scale * root.Home, Design = scale * root.Design, Image = null });
                parent = id;
            }
            Joint(1, frequency, node.Origin);
            Joint(2, -2 * frequency, Arm(1));
            Joint(3, frequency, Arm(-1));
            Add(node with { Parent = parent, Kind = "fixed", Drive = null, ParameterId = null,
                Origin = d.Select(x => -s * x).ToArray(), OriginExpressions = null, Home = 0, Design = 0 });
        }
        return tree with { Nodes = nodes.ToArray() };
    }
}
