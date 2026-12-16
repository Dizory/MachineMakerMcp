using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class KinematicReport
{
    private sealed record Dimension(string View, string Orientation, double Offset, double[] First, double[] Second,
        string? LineColor, string? TextColor, double? LineWidth, double? TextSize);

    private static List<Dimension> ReadDimensions(JsonElement definition, KinematicPoses.Pose[] poses, DimensionStyle? defaults)
    {
        if (!definition.TryGetProperty("drawingDimensions", out var rows)) return [];
        var byId = poses.ToDictionary(pose => pose.Node.Id, StringComparer.Ordinal);
        var result = new List<Dimension>();
        foreach (var row in rows.EnumerateArray())
        {
            var a = Point(row.GetProperty("first"));
            var b = Point(row.GetProperty("second"));
            if (a == null || b == null) continue;
            result.Add(new(row.GetProperty("view").GetString()!,
                row.TryGetProperty("orientation", out var orientation) ? orientation.GetString()! : "Auto",
                row.TryGetProperty("offset", out var offset) ? offset.GetDouble() : 0, a, b,
                Text("lineColor") ?? defaults?.LineColor, Text("textColor") ?? defaults?.TextColor,
                Number("lineWidth") ?? defaults?.LineWidth, Number("textSize") ?? defaults?.TextSize));

            string? Text(string key) => row.TryGetProperty(key, out var value) ? value.GetString() : null;
            double? Number(string key) => row.TryGetProperty(key, out var value) ? value.GetDouble() : null;
        }
        return result;

        double[]? Point(JsonElement item)
        {
            if (item.ValueKind == JsonValueKind.Array) return item.EnumerateArray().Select(value => value.GetDouble()).ToArray();
            if (!byId.TryGetValue(item.GetProperty("node").GetString()!, out var owner)) return null;
            var point = item.GetProperty("local").EnumerateArray().Select(value => value.GetDouble()).ToArray();
            return Enumerable.Range(0, 3).Select(i =>
            {
                int row = i * 4;
                return owner.World[row] * point[0] + owner.World[row + 1] * point[1] +
                    owner.World[row + 2] * point[2] + owner.World[row + 3];
            }).ToArray();
        }
    }

    private static (double Dx, double Dy, double Length) Delta(Dimension row, View view)
    {
        double dx = row.Second[view.Horizontal] - row.First[view.Horizontal];
        double dy = row.Second[view.Vertical] - row.First[view.Vertical];
        return (dx, dy, row.Orientation switch
        {
            "Horizontal" => Math.Abs(dx),
            "Vertical" => Math.Abs(dy),
            _ => double.Hypot(dx, dy)
        });
    }

    private static string LineViewTitle(View view, LineView style) => style.SectionMm is double plane
        ? view.Name + (style.Cutaway ? " · разрез " : " · сечение ") + "XYZ"[3 - view.Horizontal - view.Vertical] + " = " + F(plane) + " мм"
        : style.HiddenLines ? view.Name + " · скрытые линии" : view.Name;

    private static XElement Project(View view, KinematicPoses.Pose[] poses, List<Bounds> bounds, List<Dimension> dimensions,
        CancellationToken token, LineView style, bool showMesh) =>
        H("figure", H("figcaption", LineViewTitle(view, style) + " · " + "XYZ"[view.Horizontal] + "/" + "XYZ"[view.Vertical]),
            ProjectVector(view, poses, bounds, dimensions, token, lineView: style, showMesh: showMesh));

    private static XElement ProjectVector(View view, KinematicPoses.Pose[] poses, List<Bounds> bounds,
        List<Dimension> dimensions, CancellationToken token, double? drawingScale = null, bool reverseHorizontal = false, LineView? lineView = null, bool showMesh = true)
    {
        int x = view.Horizontal, y = view.Vertical;
        bool renderLines = lineView is { HiddenLines: true } or { SectionMm: not null };
        var viewDims = dimensions.Where(dimension => dimension.View == view.Name).ToArray();
        var origins = poses.Select(pose => (X: pose.World[4 * x + 3], Y: pose.World[4 * y + 3]));
        var extent = origins.Concat(bounds.SelectMany(bound => new[]
        {
            (X: bound.Min[x], Y: bound.Min[y]), (X: bound.Max[x], Y: bound.Max[y])
        })).Concat(viewDims.SelectMany(dimension =>
        {
            var (a, b) = DimensionLine(dimension, view);
            return new[] { (X: dimension.First[x], Y: dimension.First[y]), (X: dimension.Second[x], Y: dimension.Second[y]), a, b };
        })).ToArray();
        double minX = extent.Min(p => p.X), maxX = extent.Max(p => p.X);
        double minY = extent.Min(p => p.Y), maxY = extent.Max(p => p.Y);
        if (drawingScale is double requested && ((maxX - minX) * requested > 630 || (maxY - minY) * requested > 254))
            throw DrawingError($"view {view.Name} does not fit the requested paper and scale");
        double scale = drawingScale ?? Math.Min(630 / Math.Max(1, maxX - minX), 254 / Math.Max(1, maxY - minY));
        double X(double value) => (reverseHorizontal ? maxX - value : value - minX) * scale + (720 - (maxX - minX) * scale) / 2;
        double Y(double value) => (maxY - value) * scale + (320 - (maxY - minY) * scale) / 2;
        var svg = S("svg", new XAttribute("viewBox", "0 0 720 320"), new XAttribute("role", "img"),
            S("title", view.Name + " " + "XYZ"[x] + "/" + "XYZ"[y]));
        var existing = poses.ToDictionary(pose => pose.Node.Id, StringComparer.Ordinal);
        foreach (var pose in poses)
        {
            if (pose.Node.Parent is { } parent && existing.TryGetValue(parent, out var owner))
                svg.Add(Line(owner.World[4 * x + 3], owner.World[4 * y + 3], pose.World[4 * x + 3], pose.World[4 * y + 3], "#8696a3"));
        }
        foreach (var bound in bounds)
        {
            token.ThrowIfCancellationRequested();
            if ((renderLines || showMesh) && bound.Mesh is { } mesh)
            {
                if (!renderLines) svg.Add(ProjectMesh(mesh, bound.Node, view, X, Y, token));
                continue;
            }
            if (lineView?.SectionMm != null) continue;
            string? fallbackLabel = renderLines || showMesh ? FallbackLabel(bound.ProjectionFallback) : null;
            svg.Add(S("rect", new XAttribute("data-node", bound.Node), new XAttribute("data-quality", "bounds"),
                A("x", X(reverseHorizontal ? bound.Max[x] : bound.Min[x])), A("y", Y(bound.Max[y])),
                A("width", Math.Max(drawingScale == null ? 1 : 0, (bound.Max[x] - bound.Min[x]) * scale)),
                A("height", Math.Max(drawingScale == null ? 1 : 0, (bound.Max[y] - bound.Min[y]) * scale)),
                fallbackLabel == null ? null : new XAttribute("stroke-dasharray", "5 3"),
                new XAttribute("fill", "#006eb1"), new XAttribute("fill-opacity", "0.12"),
                new XAttribute("stroke", "#006eb1"), S("title", fallbackLabel == null ? bound.Node :
                    bound.Node + " · габарит (" + fallbackLabel + ")")));
        }
        if (renderLines)
            svg.Add(DrawMeshLines(view, bounds.Where(b => b.Mesh != null).Select(b => b.Mesh!), lineView!, X, Y, token));
        foreach (var pose in poses)
        {
            double px = X(pose.World[4 * x + 3]), py = Y(pose.World[4 * y + 3]);
            svg.Add(S("circle", A("cx", px), A("cy", py), A("r", 3), new XAttribute("fill", "#243444"), S("title", pose.Node.Id)),
                Label(Math.Min(px + 5, 640), py - 5, pose.Node.Id, "#243444"));
        }
        foreach (var dim in viewDims)
        {
            var (a, b) = DimensionLine(dim, view);
            string lineColor = dim.LineColor ?? "#205c3a";
            string extensionColor = dim.LineColor ?? "#338452";
            svg.Add(Line(dim.First[x], dim.First[y], a.X, a.Y, extensionColor, dim.LineWidth),
                Line(dim.Second[x], dim.Second[y], b.X, b.Y, extensionColor, dim.LineWidth),
                Line(a.X, a.Y, b.X, b.Y, lineColor, dim.LineWidth),
                Label((X(a.X) + X(b.X)) / 2 + 3, (Y(a.Y) + Y(b.Y)) / 2 - 4,
                    F(Delta(dim, view).Length) + " мм", dim.TextColor ?? "#205c3a", dim.TextSize ?? 11));
            if (drawingScale.HasValue)
            {
                double ax = X(a.X), ay = Y(a.Y), bx = X(b.X), by = Y(b.Y);
                double length = double.Hypot(bx - ax, by - ay);
                if (length > 0)
                {
                    double ux = (bx - ax) / length, uy = (by - ay) / length;
                    double arrow = Math.Min(8, length / 3);
                    svg.Add(Arrow(ax, ay, ux, uy, arrow, lineColor), Arrow(bx, by, -ux, -uy, arrow, lineColor));
                }
            }
        }
        return svg;

        static XElement Arrow(double x, double y, double ux, double uy, double size, string fill)
        {
            double backX = x + ux * size, backY = y + uy * size, half = size / 3;
            string Point(double px, double py) => F(px) + "," + F(py);
            return S("polygon", new XAttribute("fill", fill), new XAttribute("points",
                Point(x, y) + " " + Point(backX - uy * half, backY + ux * half) + " " +
                Point(backX + uy * half, backY - ux * half)));
        }

        XElement Line(double ax, double ay, double bx, double by, string stroke, double? width = null) =>
            S("line", A("x1", X(ax)), A("x2", X(bx)), A("y1", Y(ay)), A("y2", Y(by)), new XAttribute("stroke", stroke),
                width is double w ? new XAttribute("stroke-width", V(w)) : null);
        static XElement Label(double x, double y, string text, string fill, double size = 11) =>
            S("text", A("x", x), A("y", y), new XAttribute("font-size", V(size)), new XAttribute("fill", fill), text);
        static XAttribute A(string name, double value) => new(name, F(value));
    }

    private static ((double X, double Y) A, (double X, double Y) B) DimensionLine(Dimension row, View view)
    {
        double ax = row.First[view.Horizontal], ay = row.First[view.Vertical];
        double bx = row.Second[view.Horizontal], by = row.Second[view.Vertical];
        if (row.Orientation == "Horizontal") return ((ax, ay + row.Offset), (bx, ay + row.Offset));
        if (row.Orientation == "Vertical") return ((ax + row.Offset, ay), (ax + row.Offset, by));
        var (dx, dy, length) = Delta(row, view);
        double ox = length == 0 ? 0 : -dy / length * row.Offset;
        double oy = length == 0 ? 0 : dx / length * row.Offset;
        return ((ax + ox, ay + oy), (bx + ox, by + oy));
    }

    private static XElement Measures(List<Bounds> bounds, KinematicTree tree, List<Dimension> dimensions)
    {
        var rows = bounds.Select(bound => new object?[] { bound.Node, "OSD · габарит",
            F(bound.Max[0] - bound.Min[0]), F(bound.Max[1] - bound.Min[1]), F(bound.Max[2] - bound.Min[2]) }).ToList();
        if (bounds.Count > 0) rows.Add(["Объединение доступных OSD", "OSD · габарит",
            F(bounds.Max(item => item.Max[0]) - bounds.Min(item => item.Min[0])),
            F(bounds.Max(item => item.Max[1]) - bounds.Min(item => item.Min[1])),
            F(bounds.Max(item => item.Max[2]) - bounds.Min(item => item.Min[2]))]);
        return H("section",
            rows.Count == 0 ? null : Table("Измерено по вершинам OSD", ["Узел", "Источник", "X, мм", "Y, мм", "Z, мм"], rows),
            dimensions.Count == 0 ? null : Table("Размеры по заданным точкам", ["Вид", "Направление", "Расстояние, мм"],
                dimensions.Select(row => new object?[] { row.View, row.Orientation,
                    F(Delta(row, Views.Single(view => view.Name == row.View)).Length) })),
            tree.Dimensions.Count == 0 ? null : Table("Заданные параметры определения", ["Параметр", "Значение"],
                tree.Dimensions.Select(pair => new object?[] { pair.Key, V(pair.Value) })));
    }
}
