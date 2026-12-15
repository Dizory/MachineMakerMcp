namespace MachineMakerMcp;

internal static class SwissSplitHead
{
    internal static byte[] Encode(bool rotating, CancellationToken token)
    {
        const int count = 48;
        const int layer = 2 * count;
        double[] axialFaces = rotating ? [0.25, 10.25] : [-10.25, -0.25];
        var vertices = new double[2 * layer][];
        var triangles = new int[8 * count][];

        int vertex = 0;
        foreach (double x in axialFaces)
        {
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                double angle = Math.Tau * i / count;
                double y = Math.Cos(angle);
                double z = Math.Sin(angle);
                // Round the fixed plate corners and extend the rotating hub toward +Y.
                double outer;
                if (rotating)
                    outer = y <= 0 ? 15 : Math.Max(15, Math.Min(32 / y, 16 / (Math.Abs(z) + y / 4)));
                else
                    outer = Math.Min(20, 16 / Math.Max(Math.Abs(y), Math.Abs(z)));

                vertices[vertex++] = [x, RoundCoordinate(6 * y), RoundCoordinate(6 * z)];
                vertices[vertex++] = [x, RoundCoordinate(outer * y), RoundCoordinate(outer * z)];
            }
        }

        int triangle = 0;
        for (int i = 0; i < count; i++)
        {
            int a = 2 * i;
            int b = 2 * ((i + 1) % count);
            int c = a + layer;
            int d = b + layer;
            Quad(a, b, b + 1, a + 1);          // -X face
            Quad(c, c + 1, d + 1, d);          // +X face
            Quad(a + 1, b + 1, d + 1, c + 1);  // Outer wall
            Quad(a, c, d, b);                  // Through bore
        }

        double[] pose =
        [
            1, 0, 0, 12.5,
            0, 1, 0, -25.25,
            0, 0, 1, 37.75,
            0, 0, 0, 1
        ];
        double[] color = rotating ? [0.1, 0.48, 0.82] : [0.94, 0.65, 0.21];
        return OsdMeshWriter.Encode(new OsdMesh(vertices, triangles), pose, "The CAM", color, token);

        void Quad(int a, int b, int c, int d)
        {
            triangles[triangle++] = [a, b, c];
            triangles[triangle++] = [a, c, d];
        }
    }

    private static double RoundCoordinate(double coordinate)
    {
        double rounded = Math.Round(coordinate, 6);
        // The serialized vertices retain the sign of a coordinate rounded to zero.
        return rounded == 0 ? Math.CopySign(0, coordinate) : rounded;
    }
}
