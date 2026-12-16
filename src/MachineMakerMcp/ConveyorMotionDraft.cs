using System.Globalization;
using System.Text.Json;

namespace MachineMakerMcp;

internal sealed partial class ConveyorMotionDraft
{
    private const double Degrees = 180 / Math.PI;
    private const string PathAddress = "Path";
    private const string PathNode = "ConveyorPath";
    private readonly ConveyorMotion.Result motion;
    private readonly LoadBinding[] bindings;
    private readonly ConveyorRoute.Section? routeAxisSection;

    private sealed record LoadBinding(string LoadId, string NodeId, string Suffix, string[] Addresses)
    {
        public string RouteAddress => Suffix == "1" ? PathAddress : PathAddress + Suffix;
        public string RouteNode => Suffix == "1" ? PathNode : PathNode + Suffix;
    }

    private ConveyorMotionDraft(ConveyorMotion.Result motion, ConveyorRoute.Section[] sections)
    {
        this.motion = motion;
        if (motion.AxisMode == "routeAxis" && motion.Program == null)
            routeAxisSection = sections.Single(section => section.Id == motion.Sections[0]);
        bindings = motion.Placements.Select((placement, index) =>
        {
            string suffix = (index + 1).ToString(CultureInfo.InvariantCulture);
            return new LoadBinding(placement.Load.Id, "ConveyorLoad" + suffix, suffix,
                ["X" + suffix, "Y" + suffix, "Z" + suffix, "C" + suffix, "A" + suffix]);
        }).ToArray();
    }

    internal static ConveyorMotionDraft Read(ConveyorWorker.Job job, ConveyorRoute.Section[] sections, CancellationToken token)
    {
        var motion = ConveyorMotion.Preview(job.Definition, job.Scenario!.Value, token, sections);
        foreach (var placement in motion.Placements)
            if (new[] { placement.Load.Length, placement.Load.Width, placement.Load.Height }.Any(size => size is < 0.0001 or > 1_000_000))
                throw new InvalidDataException("CONVEYOR_MOTION_INPUT: load mesh dimensions must be in [0.0001, 1000000] mm");
        return new(motion, sections);
    }

    internal void WriteLoads(List<object> nodes, List<string> files, StepImageDirectory images,
        ConveyorRoute.Section[] sections, CancellationToken token)
    {
        if (routeAxisSection != null)
        {
            WriteRouteAxis(nodes, files, images, routeAxisSection, token);
            return;
        }

        if (motion.Program is { } program)
        {
            WriteTimeAxis(nodes, files, images, program, token);
            return;
        }

        var bound = sections.Where(section => motion.Sections.Contains(section.Id))
            .Max(section => section.Position.Coordinates.Max(Math.Abs) + section.PathLength) + 1;
        double yawBound = 180 + 361 * motion.Sections.Length;
        var limits = new[] { bound, bound, bound, yawBound, 90 };
        string[] axes = ["X", "Y", "Z", "Yaw", "Pitch"];
        int[][] directions = [[1, 0, 0], [0, 1, 0], [0, 0, 1], [0, 0, 1], [1, 0, 0]];
        for (int i = 0; i < bindings.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var binding = bindings[i];
            var placement = motion.Placements[i];
            var home = Commands(placement.InitialFrame);
            string parent = "Conveyor";
            for (int axis = 0; axis < axes.Length; axis++)
            {
                string id = binding.NodeId + axes[axis];
                nodes.Add(new
                {
                    id, parent,
                    kind = axis < 3 ? "linear" : "rotary",
                    address = binding.Addresses[axis],
                    direction = directions[axis],
                    home = home[axis],
                    min = -limits[axis],
                    max = limits[axis],
                    supportShortestPathRotation = axis >= 3 ? (bool?)false : null
                });
                parent = id;
            }
            WriteBox(nodes, files, images, binding.NodeId, parent, placement.Load, [0, 0, 0], 0, token);
        }
    }

    private void WriteRouteAxis(List<object> nodes, List<string> files, StepImageDirectory images,
        ConveyorRoute.Section section, CancellationToken token)
    {
        bool curved = section.Kind == "curvedBelt";
        string kind = curved ? "rotary" : "linear";
        var (sin, cos) = Math.SinCos(section.Yaw);
        double radius = curved ? Math.CopySign(section.Radius, section.Sweep) : 0;
        double[] radial = [cos * radius, sin * radius, 0];
        double[] pivot = [section.Position.X - radial[0], section.Position.Y - radial[1], section.Position.Z];
        double[] direction = curved ? [0, 0, Math.Sign(section.Sweep)] : [-sin, cos, 0];
        double max = PathValue(section.PathLength);
        for (int i = 0; i < bindings.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var placement = motion.Placements[i];
            var binding = bindings[i];
            nodes.Add(new
            {
                id = binding.RouteNode, parent = "Conveyor", kind, address = binding.RouteAddress,
                direction, home = PathValue(placement.Load.Distance), min = 0, max,
                supportShortestPathRotation = curved ? (bool?)false : null
            });
            string follower = binding.NodeId + "Travel";
            nodes.Add(new
            {
                id = follower, parent = "Conveyor", kind, origin = pivot, direction, min = 0, max,
                drive = new { source = binding.RouteNode, ratio = 1 }
            });
            WriteBox(nodes, files, images, binding.NodeId, follower, placement.Load, radial, section.Yaw * Degrees, token);
        }
    }

    private static void WriteBox(List<object> nodes, List<string> files, StepImageDirectory images, string id, string parent,
        ConveyorMotion.Load load, double[] origin, double yaw, CancellationToken token)
    {
        string name = id + ".osd";
        byte[] osd = ConveyorMesh.BuildLoad(load, token);
        string sha256 = OsdTools.Hash(osd);
        images.Write(name, osd, sha256);
        files.Add(name);
        nodes.Add(new
        {
            id, parent, kind = "fixed", origin, rotation = new[] { 0, 0, yaw },
            image = new { path = Path.Combine(images.Path, name), sha256 }
        });
    }

    internal object Describe(CancellationToken token)
    {
        var samples = new List<object>(motion.Samples.Count);
        foreach (var sample in motion.Samples)
        {
            token.ThrowIfCancellationRequested();
            var visible = sample.Loads.ToDictionary(position => position.LoadId, StringComparer.Ordinal);
            var positions = new Dictionary<string, double>(bindings.Length * 5, StringComparer.Ordinal);
            if (motion.Program is { IsDistance: false })
                positions.Add(TimeAddress, sample.Time);
            else if (motion.AxisMode == "routeAxis")
            {
                for (int i = 0; i < bindings.Length; i++)
                {
                    var binding = bindings[i];
                    var load = visible.GetValueOrDefault(binding.LoadId);
                    positions.Add(binding.RouteAddress, PathValue(load?.RouteDistance ?? motion.Placements[i].Load.Distance));
                }
            }
            else
            {
                for (int i = 0; i < bindings.Length; i++)
                {
                    var binding = bindings[i];
                    var frame = visible.GetValueOrDefault(binding.LoadId)?.Frame ?? motion.Placements[i].InitialFrame;
                    var commands = Commands(frame);
                    for (int axis = 0; axis < commands.Length; axis++)
                        positions.Add(binding.Addresses[axis], commands[axis]);
                }
            }
            samples.Add(new
            {
                sample.Time, axisPositions = positions,
                loads = sample.Loads.Select(position => new { position.LoadId, position.State, position.RouteDistance }).ToArray(),
                sample.Diagnostics
            });
        }
        return new
        {
            schema = "mm.conveyor-axis-motion/1", mode = motion.AxisMode, motion.RouteLength, motion.Sections,
            pathAxes = motion.AxisMode != "routeAxis" ? null : bindings.Select(binding => new
            {
                binding.LoadId, address = binding.RouteAddress, units = routeAxisSection?.Kind == "curvedBelt" ? "deg" : "mm",
                min = 0, max = PathValue(motion.RouteLength)
            }).ToArray(),
            pathAxis = motion.AxisMode != "routeAxis" ? null : new
            {
                address = PathAddress, units = routeAxisSection?.Kind == "curvedBelt" ? "deg" : "mm", min = 0,
                max = PathValue(motion.RouteLength)
            },
            routeTolerance = motion.Program is { IsDistance: true } distance ? new
            {
                positionToleranceMm = distance.PositionTolerance, angleToleranceDeg = distance.AngleTolerance
            } : null,
            timeAxis = motion.Program is { IsDistance: false } time ? new
            {
                address = TimeAddress, units = "s", min = 0, max = time.End,
                positionToleranceMm = time.PositionTolerance, angleToleranceDeg = time.AngleTolerance
            } : null,
            loads = bindings.Select(binding => new
            {
                binding.LoadId, binding.NodeId,
                model = "Images/" + binding.NodeId + ".osd",
                axisAddresses = motion.Program is { IsDistance: false } ? (object)new { time = TimeAddress } : motion.AxisMode != "routeAxis"
                    ? (object)new { x = binding.Addresses[0], y = binding.Addresses[1], z = binding.Addresses[2],
                        yaw = binding.Addresses[3], pitch = binding.Addresses[4] }
                    : new { path = binding.RouteAddress }
            }).ToArray(),
            samples
        };
    }

    private static double[] Commands(ConveyorMotion.LoadFrame frame) =>
        [frame.Position[0], frame.Position[1], frame.Position[2], frame.Yaw * Degrees, frame.Pitch * Degrees];

    private double PathValue(double distance) =>
        routeAxisSection is { Kind: "curvedBelt" } section ? distance / section.Radius * Degrees : distance;
}
