namespace MachineMakerMcp;

internal static class ConveyorMesh
{
    private const int RollerSegments = 12;
    private const int MaxTotalTriangles = 1_000_000;

    internal static byte[] BuildLoad(ConveyorMotion.Load load, CancellationToken token)
    {
        double x = load.Width / 2, y = load.Length / 2, z = load.Height;
        double[][] vertices = [[-x, -y, 0], [x, -y, 0], [x, y, 0], [-x, y, 0],
            [-x, -y, z], [x, -y, z], [x, y, z], [-x, y, z]];
        int[][] triangles = [[0, 3, 2], [0, 2, 1], [4, 5, 6], [4, 6, 7],
            [0, 1, 5], [0, 5, 4], [1, 2, 6], [1, 6, 5],
            [2, 3, 7], [2, 7, 6], [3, 0, 4], [3, 4, 7]];
        return OsdMeshWriter.Encode(new(vertices, triangles),
            [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1], "SprutCAM", [.78, .5, .2], token);
    }

    internal static byte[] Build(ConveyorRoute.Section section, ref int totalTriangles, CancellationToken token)
    {
        bool rollers = section.Kind == "roller";
        int spans = section.Kind is "straightBelt" or "roller" || section.Kind == "inclinedBelt" && section.Grade == 0 ? 1 :
            Math.Clamp((int)Math.Ceiling(section.PathLength / 50), 16, 4096);
        var stations = Enumerable.Range(0, spans + 1)
            .Select(i => i == spans ? section.PathLength : section.PathLength * i / spans).ToList();
        if (section.Kind == "inclinedBelt" && section.Grade != 0)
        {
            // Sample both changes of curvature explicitly even when a transition is shorter than a span.
            InsertStation(section.Transition);
            InsertStation(section.PathLength - section.Transition);
        }
        var frames = stations.Select(section.At).ToArray();
        int rollerCount = rollers ? (int)Math.Floor(section.PathLength / section.RollerPitch) : 0;
        int sweepTriangles = (frames.Length - 1) * 8 + 4;
        int triangles = rollers ? 2 * sweepTriangles + rollerCount * RollerSegments * 4 : 3 * sweepTriangles;
        totalTriangles += triangles;
        if (totalTriangles > MaxTotalTriangles || triangles > OsdMesh.Limit)
            throw new InvalidDataException("CONVEYOR_GEOMETRY_CAPACITY");

        var vertices = new List<double[]>();
        var sides = new List<int[]>(triangles);
        double half = section.Width / 2;
        double frameBottom = rollers ? -Math.Max(45, section.RollerDiameter + 5) : -55;
        Sweep(-half - 20, -half, frameBottom, -2);
        Sweep(half, half + 20, frameBottom, -2);
        if (rollers)
        {
            double radius = section.RollerDiameter / 2;
            double firstCenter = (section.PathLength - (rollerCount - 1) * section.RollerPitch) / 2;
            for (int i = 0; i < rollerCount; i++) Roller(firstCenter + i * section.RollerPitch, radius);
        }
        else Sweep(-half, half, -12, 0);

        double[] color = rollers ? [.68, .73, .78] : [.3, .39, .45];
        return OsdMeshWriter.Encode(new(vertices.ToArray(), sides.ToArray()),
            [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1], "SprutCAM", color, token);

        void InsertStation(double value)
        {
            int index = stations.BinarySearch(value);
            if (index >= 0) return;
            index = ~index;
            // At export coordinates the OSD stores Float32. Near-identical adjacent samples can collapse a face.
            double epsilon = Math.Max(1e-5, section.PathLength * 1.5e-7);
            if (value - stations[index - 1] > epsilon && stations[index] - value > epsilon)
                stations.Insert(index, value);
        }

        void Sweep(double left, double right, double bottom, double top)
        {
            int start = vertices.Count;
            foreach (var frame in frames)
            {
                token.ThrowIfCancellationRequested();
                vertices.Add(frame.CrossSection(left, bottom).Coordinates);
                vertices.Add(frame.CrossSection(right, bottom).Coordinates);
                vertices.Add(frame.CrossSection(right, top).Coordinates);
                vertices.Add(frame.CrossSection(left, top).Coordinates);
            }
            Quad(start, start + 1, start + 2, start + 3);
            int end = vertices.Count - 4;
            Quad(end, end + 3, end + 2, end + 1);
            for (int row = start; row < end; row += 4)
                for (int side = 0; side < 4; side++)
                {
                    int next = (side + 1) % 4;
                    Quad(row + side, row + 4 + side, row + 4 + next, row + next);
                }
        }

        void Roller(double centerY, double radius)
        {
            token.ThrowIfCancellationRequested();
            int left = vertices.Count, right = left + RollerSegments;
            foreach (double x in new[] { -half, half })
                for (int j = 0; j < RollerSegments; j++)
                {
                    var (sin, cos) = Math.SinCos(j * Math.Tau / RollerSegments);
                    vertices.Add([x, centerY + radius * cos, radius * (sin - 1)]);
                }
            int leftCenter = vertices.Count, rightCenter = leftCenter + 1;
            vertices.Add([-half, centerY, -radius]);
            vertices.Add([half, centerY, -radius]);
            for (int j = 0; j < RollerSegments; j++)
            {
                int next = (j + 1) % RollerSegments;
                sides.Add([leftCenter, left + next, left + j]);
                sides.Add([rightCenter, right + j, right + next]);
                Quad(left + j, left + next, right + next, right + j);
            }
        }

        void Quad(int a, int b, int c, int d)
        {
            sides.Add([a, b, c]);
            sides.Add([a, c, d]);
        }
    }
}
