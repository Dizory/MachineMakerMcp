using System.Text.Json;

namespace MachineMakerMcp;

internal sealed partial class ConveyorMotionDraft
{
    private const string TimeAddress = "Time";
    private const string TimeNode = "ConveyorTime";

    private void WriteTimeAxis(List<object> nodes, List<string> files, StepImageDirectory images,
        ConveyorMotion.TimeProgram program, CancellationToken token)
    {
        if (!program.IsDistance) nodes.Add(new { id = TimeNode, parent = "Conveyor", kind = "rotary", address = TimeAddress,
            min = 0, max = program.End, direction = new[] { 0, 0, 1 }, supportShortestPathRotation = false });
        string[] axes = ["Yaw", "Pitch"];
        double[][] directions = [[0, 0, 1], [1, 0, 0]];
        for (int i = 0; i < bindings.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var binding = bindings[i];
            string source = program.IsDistance ? binding.RouteNode : TimeNode;
            double home = program.IsDistance ? motion.Placements[i].Load.Distance : 0;
            if (program.IsDistance)
                nodes.Add(new { id = source, parent = "Conveyor", kind = "linear", address = binding.RouteAddress,
                    min = 0, max = program.End, home, design = 0, direction = new[] { 0, 0, 1 } });
            var track = program.Tracks[program.IsDistance ? 0 : i];
            var commands = track.Select(knot => Commands(knot.Frame)).ToArray();
            string parent = WriteTranslation(nodes, binding.NodeId, track, commands, program, source);
            for (int axis = 0; axis < axes.Length; axis++)
            {
                string id = binding.NodeId + axes[axis];
                double start = commands[0][axis + 3];
                double[] direction = directions[axis];
                if (start != 0)
                {
                    string frame = id + "Initial";
                    nodes.Add(new
                    {
                        id = frame, parent, kind = "fixed",
                        rotation = direction.Select(d => d * start).ToArray()
                    });
                    parent = frame;
                }
                var points = commands.Select((value, j) => new[] { track[j].Time, value[axis + 3] - start }).ToArray();
                double min = points.Min(point => point[1]);
                double max = points.Max(point => point[1]);
                if (min == max) continue;

                double xmlTolerance = program.AngleTolerance / 2;
                nodes.Add(new { id, parent, kind = "rotary", direction, min, max,
                    drive = new { source, xmlTolerance, law = new { type = "table", points } } });
                parent = id;
            }
            WriteBox(nodes, files, images, binding.NodeId, parent, motion.Placements[i].Load, [0, 0, 0], 0, token);
        }
    }

    private static string WriteTranslation(List<object> nodes, string id, ConveyorMotion.TimeKnot[] track,
        double[][] commands, ConveyorMotion.TimeProgram program, string source)
    {
        double[][] directions = [[1, 0, 0], [0, 1, 0], [0, 0, 1]];
        var dummy = new List<object>
        {
            new { id = "Base", kind = "base" },
            new { id = TimeNode, parent = "Base", kind = "rotary", address = TimeAddress,
                min = 0, max = program.End, direction = directions[2], supportShortestPathRotation = false }
        };
        for (int axis = 0; axis < 3; axis++)
        {
            double home = commands[0][axis];
            var points = commands.Select((value, j) => new[] { track[j].Time, value[axis] - home }).ToArray();
            double min = points.Min(point => point[1]);
            double max = points.Max(point => point[1]);
            if (min == max) continue;
            dummy.Add(new { id = id + "Coordinate" + axis, parent = "Base", kind = "linear",
                direction = directions[axis], min, max, drive = new { source = TimeNode, law = new { type = "table", points } } });
        }
        var tree = KinematicTree.Parse(JsonSerializer.SerializeToElement(new { name = id, nodes = dummy }));
        var root = tree.Nodes.Single(node => node.Id == TimeNode);
        var terms = new SortedDictionary<double, (double[] Cos, double[] Sin)>();
        double tolerance = program.PositionTolerance * 0.75 / Math.Sqrt(3);
        foreach (var node in tree.Nodes.Where(node => node.Drive != null))
        {
            int axis = node.Id[^1] - '0';
            var approximation = KinematicHarmonics.Fit(node, root, tolerance, 30);
            foreach (var term in approximation.Harmonics)
            {
                if (!terms.TryGetValue(term.Frequency, out var term3d))
                    terms.Add(term.Frequency, term3d = (new double[3], new double[3]));
                term3d.Cos[axis] = term.Cosine;
                term3d.Sin[axis] = term.Sine;
            }
        }

        string parent = "Conveyor";
        double[] origin = commands[0][..3];
        int sequence = 0;
        foreach (var (frequency, (cosine, sine)) in terms)
        {
            // A harmonic in XYZ traces an ellipse in the plane spanned by its
            // coefficients. Two counterrotating arms generate it together.
            double[] normal = Cross(cosine, sine);
            double norm = Norm(normal);
            if (norm < Math.ScaleB(Norm(cosine) * Norm(sine), -40) || norm == 0)
            {
                var direction = Norm(cosine) >= Norm(sine) ? cosine : sine;
                var perpendicular = Math.Abs(direction[0]) < Math.Abs(direction[1]) ? directions[0] : directions[1];
                normal = Cross(direction, perpendicular);
                norm = Norm(normal);
            }
            normal = normal.Select(component => component / norm).ToArray();
            double[] quadrature = Cross(normal, sine);
            Joint(frequency, normal, origin);
            Joint(2 * frequency, normal.Select(n => -n).ToArray(),
                cosine.Zip(quadrature, (c, q) => (c - q) / 2).ToArray());
            Joint(frequency, normal, cosine.Zip(quadrature, (c, q) => (c + q) / 2).ToArray());
            origin = cosine.Select(c => -c).ToArray();
        }
        string frame = id + "Position";
        nodes.Add(new { id = frame, parent, kind = "fixed", origin });
        return frame;

        void Joint(double ratio, double[] direction, double[] pivot)
        {
            string joint = id + "Travel" + ++sequence;
            nodes.Add(new { id = joint, parent, kind = "rotary", direction, origin = pivot, min = 0,
                max = ratio * program.End, drive = new { source, ratio, ratioUnit = program.IsDistance ? "degPerMm" : null } });
            parent = joint;
        }

        static double[] Cross(double[] a, double[] b) =>
            [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];

        static double Norm(double[] vector) => double.Hypot(double.Hypot(vector[0], vector[1]), vector[2]);
    }
}
