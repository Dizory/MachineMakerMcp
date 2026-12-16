using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace MachineMakerMcp;

internal static partial class KinematicReport
{
    private static OsdMesh PlaceMesh(OsdMesh mesh, double[] transform, CancellationToken token)
    {
        var vertices = new double[mesh.Vertices.Length][];
        for (int i = 0; i < vertices.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = mesh.Vertices[i];
            var point = new double[3];
            for (int axis = 0; axis < 3; axis++)
            {
                int row = 4 * axis;
                point[axis] = transform[row] * source[0] + transform[row + 1] * source[1] +
                    transform[row + 2] * source[2] + transform[row + 3];
            }
            vertices[i] = point;
        }
        return mesh with { Vertices = vertices };
    }

    private static XElement ProjectMesh(OsdMesh mesh, string node, View view, Func<double, double> x, Func<double, double> y,
        CancellationToken token)
    {
        var vertices = mesh.Vertices.Select(point => (X: x(point[view.Horizontal]), Y: y(point[view.Vertical]))).ToArray();
        var faces = new StringBuilder();
        var edges = new StringBuilder();
        foreach (var triangle in mesh.Triangles)
        {
            token.ThrowIfCancellationRequested();
            var a = vertices[triangle[0]];
            var b = vertices[triangle[1]];
            var c = vertices[triangle[2]];
            double area2 = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
            if (area2 == 0)
            {
                // A face seen edge on contributes its longest projected segment.
                double ab = Distance(a, b), ac = Distance(a, c), bc = Distance(b, c);
                if (ab >= ac && ab >= bc) AppendLine(edges, a, b);
                else if (ac >= bc) AppendLine(edges, a, c);
                else AppendLine(edges, b, c);
                continue;
            }
            // Same winding makes the nonzero fill draw the projected union, including overlaps.
            if (area2 < 0) (b, c) = (c, b);
            AppendPoint(faces.Append('M'), a);
            AppendPoint(faces.Append('L'), b);
            AppendPoint(faces.Append(' '), c);
            faces.Append('Z');
        }
        return S("g", new XAttribute("data-node", node), new XAttribute("data-quality", "mesh"),
            new XAttribute("opacity", "0.32"), S("title", node + " · ортогональная проекция сетки OSD"),
            edges.Length == 0 ? null : S("path", new XAttribute("d", edges.ToString()), new XAttribute("fill", "none"),
                new XAttribute("stroke", "#006eb1"), new XAttribute("stroke-width", "0.5")),
            faces.Length == 0 ? null : S("path", new XAttribute("d", faces.ToString()),
                new XAttribute("fill", "#006eb1"), new XAttribute("fill-rule", "nonzero")));

        static double Distance((double X, double Y) a, (double X, double Y) b) => double.Hypot(a.X - b.X, a.Y - b.Y);

        static void AppendLine(StringBuilder output, (double X, double Y) a, (double X, double Y) b)
        {
            if (a == b) return;
            AppendPoint(output.Append('M'), a);
            AppendPoint(output.Append('L'), b);
        }

        static void AppendPoint(StringBuilder output, (double X, double Y) point) => output
            .Append(point.X.ToString("0.######", CultureInfo.InvariantCulture)).Append(' ')
            .Append(point.Y.ToString("0.######", CultureInfo.InvariantCulture));
    }
}
