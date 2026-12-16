namespace MachineMakerMcp;

// Independent closed shells in the local coordinates of a single machine node.
internal sealed class KinematicSolidMesh
{
    private readonly List<double[]> vertices = [];
    private readonly List<int[]> triangles = [];

    internal void Box(double[] center, double[] size, double angle = 0)
    {
        var (s, c) = Math.SinCos(angle);
        int start = vertices.Count;
        double x = size[0]/2, y = size[1]/2, z = size[2]/2;
        foreach (double h in new[] { -z, z })
            foreach (var (u, v) in new[] { (-x,-y), (x,-y), (x,y), (-x,y) })
                vertices.Add([center[0]+u*c-v*s, center[1]+u*s+v*c, center[2]+h]);
        Quad(start, start+3, start+2, start+1);
        Quad(start+4, start+5, start+6, start+7);
        for (int i = 0; i < 4; i++)
        {
            int a = start+i, b = start+(i+1)%4;
            Quad(a,b,b+4,a+4);
        }
    }

    // Ends lie on z0 and z1. The inner wall and annular caps keep spindle bores open.
    internal void Sleeve(double radius, double z0, double z1, double bore = 0, int segments = 64)
    {
        if (!(z0 < z1 && radius > bore && bore >= 0 && segments >= 3))
            throw new InvalidDataException("Invalid revolved profile.");
        int Ring(double r, double z)
        {
            int start = vertices.Count;
            for (int i = 0; i < segments; i++)
            {
                var (sin, cos) = Math.SinCos(i * Math.Tau / segments);
                vertices.Add([r*cos, r*sin, z]);
            }
            return start;
        }

        int low = Ring(radius, z0), high = Ring(radius, z1);
        int innerLow = bore == 0 ? vertices.Count : Ring(bore,z0);
        if (bore == 0) vertices.Add([0,0,z0]);
        int innerHigh = bore == 0 ? vertices.Count : Ring(bore,z1);
        if (bore == 0) vertices.Add([0,0,z1]);
        for (int i = 0; i < segments; i++)
        {
            int j = (i+1)%segments;
            Quad(low+i,low+j,high+j,high+i);
            if (bore == 0)
            {
                triangles.Add([innerLow,low+j,low+i]);
                triangles.Add([innerHigh,high+i,high+j]);
                continue;
            }
            Quad(innerLow+j,innerLow+i,innerHigh+i,innerHigh+j);
            Quad(high+i,high+j,innerHigh+j,innerHigh+i);
            Quad(low+j,low+i,innerLow+i,innerLow+j);
        }
    }

    private void Quad(int a, int b, int c, int d)
    {
        triangles.Add([a,b,c]);
        triangles.Add([a,c,d]);
    }

    internal byte[] Encode(double[] color, CancellationToken token, double[]? transform = null) =>
        OsdMeshWriter.Encode(new OsdMesh(vertices.ToArray(), triangles.ToArray()),
            transform ?? [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1], "SprutCAM", color, token);
}
