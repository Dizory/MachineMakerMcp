using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "create_kinematic_report", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Сохранить локальный печатный HTML-отчёт по явному definition: проекции, размеры, ход осей и дополнительные векторные листы SVG.")]
    public static Task<string> CreateKinematicReport(
        [Description("Явное definition с nodes. Подключённые локальные OSD читаются по path и sha256.")]
        JsonElement definition,
        [Description("Положения по адресам осей. По умолчанию используются home.")] JsonElement? positions = null,
        [Description("bounds — габариты, mesh — заливка проекции OSD, hiddenLines — видимые и скрытые рёбра OSD.")]
        string projectionMode = "bounds",
        CancellationToken cancellationToken = default,
        [Description("Листы SVG: {paper?:A4|A3, scale:{paper,model}, views?:[{name:Front|Side|Top, reverseHorizontal?, hiddenLines?, sectionMm?, cutaway?}], documentNumber?, revision?, author?, dimensionStyle?, dimensionStyleFromXml?}. Масштаб задаётся целыми частями на бумаге и в модели.")] JsonElement? drawing = null) =>
        Run(cancellationToken, () => KinematicReport.Create(definition, positions, projectionMode, cancellationToken, drawing));

    internal static async Task<XElement> ReadDrawingStyleSchema(string path, string sha256, CancellationToken token)
    {
        byte[] bytes = await Snapshot(path, sha256, token, ".xml", limit: LinksXmlLimit);
        var schema = LoadDraftXml(bytes);
        if (schema.Root?.Name != "SCCollection" ||
            schema.Root.Elements("SCType").Select(e => e.Element("Schema")).OfType<XElement>().ToArray() is not [var machine])
            throw new McpException("KINEMATIC_TEMPLATE_LAYOUT");
        return machine;
    }

    public static Task<string> CreateKinematicReport(JsonElement definition, JsonElement? positions,
        CancellationToken cancellationToken) => CreateKinematicReport(definition, positions, "bounds", cancellationToken);
}

internal static partial class KinematicReport
{
    private static readonly XNamespace Html = "http://www.w3.org/1999/xhtml";
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    private const int MeshNodeVertexLimit = 18_000, MeshReportVertexLimit = 42_000;
    private sealed record Bounds(string Node, double[] Min, double[] Max, OsdMesh? Mesh, string? ProjectionFallback);
    private sealed record View(string Name, int Horizontal, int Vertical);
    private static readonly View[] Views = [new("Front", 0, 2), new("Side", 1, 2), new("Top", 0, 1)];
    private static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string V(double value) => value.ToString("G9", CultureInfo.InvariantCulture);
    private static XElement H(string name, params object?[] children) => new(Html + name, children);
    private static XElement S(string name, params object?[] children) => new(Svg + name, children);

    internal static async Task<object> Create(JsonElement definition, JsonElement? positions, string projectionMode,
        CancellationToken token, JsonElement? drawing = null)
    {
        token.ThrowIfCancellationRequested();
        if (projectionMode is not ("bounds" or "mesh" or "hiddenLines"))
            throw new McpException("KINEMATIC_REPORT_PROJECTION: use bounds, mesh or hiddenLines.");
        bool hiddenLines = projectionMode == "hiddenLines";
        var drawingOptions = drawing.HasValue ? await ReadDrawing(drawing.Value, hiddenLines, token) : null;
        bool showMesh = projectionMode != "bounds";
        bool loadMesh = showMesh ||
            drawingOptions?.Views.Any(v => v.Lines.HiddenLines || v.Lines.SectionMm.HasValue) == true;
        LineView LineStyle(View view) =>
            drawingOptions?.Views.FirstOrDefault(v => v.View == view)?.Lines ?? new(hiddenLines);
        var tree = KinematicTree.Parse(definition);
        _ = KinematicXml.Build(tree, definition, "Preview", Guid.Empty, previewOnly: true);
        var poses = KinematicPoses.Solve(tree, positions).Where(pose => !tree.Equipment.IsInactive(pose.Node.Id)).ToArray();
        var normalization = KinematicPoses.ImageTransforms(tree);
        var bounds = new List<Bounds>();
        var missing = new List<string>();
        int remaining = 128 * 1024 * 1024;
        int remainingMeshVertices = MeshReportVertexLimit;
        foreach (var pose in poses)
        {
            token.ThrowIfCancellationRequested();
            if (pose.Node.Image is not { } image) continue;
            try
            {
                if (remaining <= 0) { missing.Add(pose.Node.Id); continue; }
                byte[] bytes = await OsdTools.Snapshot(image.Path, image.Sha256, token, limit: Math.Min(remaining, StepWorker.ImageLimit));
                remaining -= bytes.Length;
                // The editor's normalization includes the XML basis conversion. Poses here are in author frames.
                var transform = image.Frame == "local" ? pose.World : KinematicPoses.Multiply(pose.World,
                    KinematicPoses.Multiply(KinematicXml.Basis(pose.Node), normalization[pose.Node.Id]));
                var accumulator = new OsdExchange.SurfaceBounds(transform);
                var summary = OsdExchange.Read(bytes, token, out _, projections: [accumulator]);
                if (accumulator.Limits is [var min, var max] &&
                    min.Concat(max).All(value => Math.Abs(value) <= 1e100))
                {
                    OsdMesh? mesh = null;
                    string? fallback = null;
                    if (loadMesh)
                    {
                        if (summary.surfaceVertices > Math.Min(MeshNodeVertexLimit, remainingMeshVertices))
                            fallback = "meshVertexBudget";
                        else
                        {
                            remainingMeshVertices -= summary.surfaceVertices;
                            var decoded = OsdMesh.Decode(bytes, placed: true, token);
                            if (decoded.Triangles.Length == 0) fallback = "noTriangles";
                            else mesh = PlaceMesh(decoded, transform, token);
                        }
                    }
                    bounds.Add(new(pose.Node.Id, min, max, mesh, fallback));
                }
                else
                    missing.Add(pose.Node.Id);
            }
            catch (Exception ex) when (ex is McpException or IOException or UnauthorizedAccessException
                or InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
            {
                missing.Add(pose.Node.Id);
            }
        }

        var dimensions = ReadDimensions(definition, poses, drawingOptions?.DimensionDefaults);
        var fallbackNodes = bounds.Where(bound => bound.ProjectionFallback != null)
            .Select(bound => bound.Node + " (" + FallbackLabel(bound.ProjectionFallback) + ")").ToArray();
        var doc = H("html", new XAttribute("lang", "ru"),
            H("head", H("meta", new XAttribute("charset", "utf-8")),
                H("meta", new XAttribute("http-equiv", "Content-Security-Policy"),
                    new XAttribute("content", "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'")),
                H("title", tree.Name),
                H("style", "body{font:14px system-ui,sans-serif;color:#142231;margin:24px} h1,h2{margin-bottom:8px} " +
                    "svg{width:100%;height:auto;border:1px solid #becbd4} figure{margin:0 0 14px;break-inside:avoid} " +
                    "figcaption{font-weight:bold;margin:6px 0} table{width:100%;border-collapse:collapse;margin-bottom:16px} " +
                    "th,td{text-align:left;padding:5px;border-bottom:1px solid #becbd4} tr{break-inside:avoid} " +
                    "@media print{body{margin:0} thead{display:table-header-group}}")),
            H("body", H("h1", tree.Name), H("p", "Группа ", tree.Group, ". Положение осей показано в таблице."),
                H("p", (hiddenLines || drawingOptions?.Views.Any(v => v.Lines.HiddenLines || v.Lines.SectionMm.HasValue) == true
                    ? "Сплошные линии показывают видимые рёбра или сечение сетки. Штриховые линии показывают скрытые рёбра или габарит без сетки. " : projectionMode == "mesh" ? "Синяя заливка показывает объединение ортогонально спроецированных треугольников каждого OSD. " +
                    "Штриховые прямоугольники показывают габариты деталей, для которых сетка не выведена. " :
                    "Синие прямоугольники показывают габариты вершин OSD в выбранной позе. ") + "Точки показывают начала узлов. " +
                    "Зелёные линии показывают размеры по заданным точкам. Условная видимость по инструменту не учитывается."),
                fallbackNodes.Length == 0 ? null : H("p", "Габарит вместо сетки у узлов ", string.Join(", ", fallbackNodes), "."),
                missing.Count == 0 ? null : H("p", "Геометрия недоступна или пуста у узлов ", string.Join(", ", missing), "."),
                Views.Select(view => Project(view, poses, bounds, dimensions, token, LineStyle(view), showMesh)),
                Measures(bounds, tree, dimensions), Axes(poses)));
        byte[] bytesOut = Encoding.UTF8.GetBytes("<!DOCTYPE html>\n" + doc.ToString(SaveOptions.DisableFormatting));
        var directory = StepImageDirectory.Create(facets: true);
        try
        {
            token.ThrowIfCancellationRequested();
            const string filename = "kinematic-report.html";
            string sha256 = OsdTools.Hash(bytesOut);
            directory.Write(filename, bytesOut, sha256);
            var drawingSheets = drawingOptions == null ? null : WriteDrawings(directory, drawingOptions, tree.Name, poses, bounds, dimensions, missing, token, showMesh);
            token.ThrowIfCancellationRequested();
            return new { schema = "mm.kinematic-report/1", path = Path.Combine(directory.Path, filename),
                sha256, nodeCount = poses.Length, geometryCount = bounds.Count, unavailableGeometry = missing,
                drawingSheets, projectionMode, meshVertexLimitPerNode = MeshNodeVertexLimit, meshVertexLimitPerReport = MeshReportVertexLimit,
                projections = bounds.Select(bound => new { node = bound.Node, mode = bound.Mesh == null ? "bounds" : "mesh",
                    triangleCount = bound.Mesh?.Triangles.Length, fallbackReason = bound.ProjectionFallback }) };
        }
        catch
        {
            directory.Cleanup();
            throw;
        }
    }

    private static string? FallbackLabel(string? reason) => reason switch
    {
        "meshVertexBudget" => "превышен бюджет вершин сетки",
        "noTriangles" => "отсутствуют треугольники",
        _ => null
    };

    private static XElement Table(string title, string[] headers, IEnumerable<object?[]> rows) =>
        H("section", H("h2", title), H("table",
            H("thead", H("tr", headers.Select(header => H("th", new XAttribute("scope", "col"), header)))),
            H("tbody", rows.Select(row => H("tr", row.Select(cell => H("td", cell)))))));

    private static XElement Axes(KinematicPoses.Pose[] poses) =>
        Table("Ходы и каналы из определения",
            ["Узел", "Адрес", "Канал", "Управление", "Ед.", "Мин.", "Макс.", "Дом", "Поза"],
            poses.Where(pose => pose.Node.IsMotion).OrderBy(pose => pose.Node.Channel).Select(pose =>
            {
                var node = pose.Node;
                return new object?[] { node.Id, node.Address ?? node.Drive?.OutputAddress ?? "—", node.Channel, node.Control,
                    node.Stations.HasValue ? "индекс" : node.Kind == "linear" ? "мм" : "°",
                    node.Unlimited ? "—" : V(node.Min), node.Unlimited ? "—" : V(node.Max), V(node.Home), V(pose.Position!.Value) };
            }));
}
