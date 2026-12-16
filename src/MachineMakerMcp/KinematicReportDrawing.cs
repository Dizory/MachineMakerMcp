using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class KinematicReport
{
    private sealed record SheetView(View View, bool ReverseHorizontal, LineView Lines);
    private sealed record DrawingOptions(string Paper, int Width, int Height, int PaperScale, int ModelScale,
        SheetView[] Views, string? Number, string? Revision, string? Author, DimensionStyle? DimensionDefaults);

    private sealed record DimensionStyle(string? LineColor, string? TextColor, double? LineWidth, double? TextSize);
    private sealed record DrawingSheet(string View, bool ReverseHorizontal, string Path, string Sha256, bool HiddenLines, double? SectionMm, bool Cutaway);

    private static async Task<DrawingOptions> ReadDrawing(JsonElement drawing, bool hiddenLines, CancellationToken token)
    {
        var fields = KinematicTree.Fields(drawing, "drawing", "paper", "scale", "views", "documentNumber", "revision", "author", "dimensionStyle", "dimensionStyleFromXml");
        string paper = KinematicTree.ReadText(fields["paper"], "drawing.paper", "A4");
        var (width, height) = paper switch
        {
            "A4" => (297, 210),
            "A3" => (420, 297),
            _ => throw DrawingError("paper must be A4 or A3")
        };
        var scale = KinematicTree.Fields(fields["scale"], "drawing.scale", "paper", "model");
        int paperScale = ReadScalePart(scale["paper"], "paper");
        int modelScale = ReadScalePart(scale["model"], "model");
        var viewInput = fields["views"];
        if (viewInput.ValueKind != JsonValueKind.Undefined &&
            (viewInput.ValueKind != JsonValueKind.Array || viewInput.GetArrayLength() is < 1 or > 3))
            throw DrawingError("views requires one to three entries");
        var views = viewInput.ValueKind == JsonValueKind.Undefined
            ? Views.Select(view => new SheetView(view, false, new(hiddenLines))).ToArray()
            : viewInput.EnumerateArray().Select(item => ReadSheetView(item, hiddenLines)).ToArray();
        if (views.Select(item => item.View.Name).Distinct(StringComparer.Ordinal).Count() != views.Length)
            throw DrawingError("view names must be distinct");

        DimensionStyle? dimensionStyle = null;
        if (fields["dimensionStyle"].ValueKind != JsonValueKind.Undefined)
        {
            var style = KinematicTree.Fields(fields["dimensionStyle"], "drawing.dimensionStyle",
                "lineColor", "textColor", "lineWidth", "textSize");
            dimensionStyle = new(Color("lineColor"), Color("textColor"), Size("lineWidth"), Size("textSize"));

            string? Color(string key) => style[key].ValueKind switch
            {
                JsonValueKind.Undefined => null,
                JsonValueKind.String when style[key].GetString() is { } color && KinematicDrawing.ValidColor(color) => color,
                _ => throw DrawingError("dimensionStyle." + key + " requires #RRGGBB")
            };

            double? Size(string key) => style[key].ValueKind switch
            {
                JsonValueKind.Undefined => null,
                JsonValueKind.Number when style[key].TryGetSingle(out float size) && float.IsFinite(size) && size > 0 => size,
                _ => throw DrawingError("dimensionStyle." + key + " requires a finite positive size")
            };
        }
        if (fields["dimensionStyleFromXml"].ValueKind != JsonValueKind.Undefined)
        {
            if (dimensionStyle != null)
                throw DrawingError("dimensionStyle and dimensionStyleFromXml are mutually exclusive");
            dimensionStyle = await ReadEditorDimensionStyle(fields["dimensionStyleFromXml"], token);
        }
        return new(paper, width, height, paperScale, modelScale, views,
            OptionalText("documentNumber"), OptionalText("revision"), OptionalText("author"), dimensionStyle);

        string? OptionalText(string key)
        {
            var value = fields[key];
            if (value.ValueKind == JsonValueKind.Undefined) return null;
            string label = KinematicTree.ReadText(value, "drawing." + key);
            if (label.Length > 40 || label.Any(char.IsControl) ||
                label.Any(c => c is '\uFFFE' or '\uFFFF'))
                throw DrawingError(key + " requires up to 40 printable characters");
            return label;
        }
    }

    private static async Task<DimensionStyle> ReadEditorDimensionStyle(JsonElement source, CancellationToken token)
    {
        const string context = "drawing.dimensionStyleFromXml";
        var fields = KinematicTree.Fields(source, context, "path", "sha256", "dimensionIndex");
        string path = KinematicTree.ReadText(fields["path"], context + ".path");
        string sha256 = KinematicTree.ReadText(fields["sha256"], context + ".sha256");
        var index = fields["dimensionIndex"];
        if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int position) || position < 0)
            throw DrawingError("dimensionStyleFromXml.dimensionIndex requires a zero-based index");
        var schema = await OsdTools.ReadDrawingStyleSchema(path, sha256, token);
        var dimension = schema.Elements().Where(e => KinematicCollisions.Id(e) == "DrawingDimensions").ToArray();
        if (dimension is not [var rows] || rows.Elements().Skip(position).FirstOrDefault() is not { } row)
            throw DrawingError("dimensionStyleFromXml.dimensionIndex does not identify a stored dimension");
        return new(Color("LineColor"), Color("TextColor"), Size("LineWidth"), Size("TextSize"));

        string? Value(string id) =>
            (string?)row.Elements().SingleOrDefault(e => KinematicCollisions.Id(e) == id)?.Attribute("DefaultValue");

        string? Color(string id) => Value(id) switch
        {
            null or "" => null,
            var color when KinematicDrawing.ValidColor(color) => color,
            _ => throw DrawingError("invalid " + id + " in editor dimension")
        };

        double? Size(string id)
        {
            string? text = Value(id);
            if (string.IsNullOrEmpty(text)) return null;
            if (!float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                out float value) || !float.IsFinite(value) || value < 0)
                throw DrawingError("invalid " + id + " in editor dimension");
            return value == 0 ? null : value;
        }
    }

    private static int ReadScalePart(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int part) && part is >= 1 and <= 10000
            ? part : throw DrawingError("scale." + name + " requires an integer from 1 to 10000");

    private static SheetView ReadSheetView(JsonElement item, bool hiddenLines)
    {
        var fields = KinematicTree.Fields(item, "drawing.views[]", "name", "reverseHorizontal", "hiddenLines", "sectionMm", "cutaway");
        var name = KinematicTree.ReadText(fields["name"], "drawing.views[].name");
        var view = Views.SingleOrDefault(view => view.Name == name) ?? throw DrawingError("unknown view " + name);
        bool reverse = fields["reverseHorizontal"].ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.False => false,
            JsonValueKind.True => true,
            _ => throw DrawingError("reverseHorizontal requires a boolean")
        };
        var sectionInput = fields["sectionMm"];
        double? section = sectionInput.ValueKind switch
        {
            JsonValueKind.Undefined => null,
            JsonValueKind.Number when sectionInput.TryGetDouble(out double value) && Math.Abs(value) <= 1e100 => value,
            _ => throw DrawingError("sectionMm requires a finite coordinate in mm")
        };
        bool hidden = fields["hiddenLines"].ValueKind switch
        {
            JsonValueKind.Undefined => hiddenLines && !section.HasValue,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw DrawingError("hiddenLines requires a boolean")
        };
        if (hidden && section.HasValue) throw DrawingError("sectionMm and hiddenLines are mutually exclusive");
        bool cutaway = fields["cutaway"].ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.False => false,
            JsonValueKind.True => true,
            _ => throw DrawingError("cutaway requires a boolean")
        };
        if (cutaway && !section.HasValue) throw DrawingError("cutaway requires sectionMm");
        return new(view, reverse, new(hidden, section, cutaway));
    }

    private static DrawingSheet[] WriteDrawings(StepImageDirectory directory, DrawingOptions drawing, string title,
        KinematicPoses.Pose[] poses, List<Bounds> bounds, List<Dimension> dimensions, List<string> missing,
        CancellationToken token, bool showMesh)
    {
        var files = new List<DrawingSheet>(drawing.Views.Length);
        for (int i = 0; i < drawing.Views.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var view = drawing.Views[i];
            var sheet = DrawSheet(drawing, view, title, i + 1, poses, bounds, dimensions, missing, token, showMesh);
            byte[] bytes = Encoding.UTF8.GetBytes(sheet.ToString(SaveOptions.DisableFormatting));
            string filename = "kinematic-" + view.View.Name.ToLowerInvariant() + ".svg";
            string sha256 = OsdTools.Hash(bytes);
            directory.Write(filename, bytes, sha256);
            files.Add(new(view.View.Name, view.ReverseHorizontal, Path.Combine(directory.Path, filename), sha256, view.Lines.HiddenLines, view.Lines.SectionMm, view.Lines.Cutaway));
        }
        return files.ToArray();
    }

    private static XElement DrawSheet(DrawingOptions drawing, SheetView sheetView, string title, int page,
        KinematicPoses.Pose[] poses, List<Bounds> bounds, List<Dimension> dimensions, List<string> missing,
        CancellationToken token, bool showMesh)
    {
        int width = drawing.Width, height = drawing.Height;
        double units = (width - 20d) / 720;
        double modelScale = (double)drawing.PaperScale / drawing.ModelScale;
        var projection = ProjectVector(sheetView.View, poses, bounds, dimensions, token,
            modelScale / units, sheetView.ReverseHorizontal, sheetView.Lines, showMesh);
        string signedHorizontal = (sheetView.ReverseHorizontal ? "−" : "+") + "XYZ"[sheetView.View.Horizontal];
        string vertical = "+" + "XYZ"[sheetView.View.Vertical];
        string format = FormattableString.Invariant($"{drawing.Paper} · {drawing.PaperScale}:{drawing.ModelScale}");
        int fallbackCount = bounds.Count(bound => bound.ProjectionFallback != null);
        int stampY = height - 31;
        string viewName = LineViewTitle(sheetView.View, sheetView.Lines) + $" · {signedHorizontal} вправо · {vertical} вверх";

        return S("svg", new XAttribute("width", $"{width}mm"), new XAttribute("height", $"{height}mm"),
            new XAttribute("viewBox", $"0 0 {width} {height}"), S("title", title),
            S("desc", $"{viewName}. {format}. Недоступная геометрия: {missing.Count}. Переход к габаритам: {fallbackCount}."),
            S("g", new XAttribute("id", "sheet-frame"),
                S("rect", new XAttribute("x", 5), new XAttribute("y", 5),
                    new XAttribute("width", width - 10), new XAttribute("height", height - 10),
                    new XAttribute("fill", "white"), new XAttribute("stroke", "#243444"), new XAttribute("stroke-width", "0.35")),
                SheetText(10, 13, viewName)),
            S("g", new XAttribute("id", "projection"),
                new XAttribute("transform", $"translate(10 19) scale({V(units)})"), projection.Elements()),
            S("g", new XAttribute("id", "print-check"),
                SheetLine(10, stampY + 10, 60, stampY + 10),
                SheetLine(10, stampY + 8, 10, stampY + 12), SheetLine(60, stampY + 8, 60, stampY + 12),
                SheetText(10, stampY + 6, "50 мм на бумаге"),
                SheetText(10, stampY + 20, $"Геометрия недоступна: {missing.Count}"),
                SheetText(10, stampY + 24, $"Габарит вместо сетки: {fallbackCount}")),
            S("g", new XAttribute("id", "title-block"),
                SheetLine(width - 177, stampY, width - 5, stampY),
                SheetLine(width - 177, stampY, width - 177, height - 5),
                SheetLine(width - 177, stampY + 8, width - 5, stampY + 8),
                SheetText(width - 173, stampY + 5.5, Abbreviate(title, 64)),
                SheetText(width - 173, stampY + 13, $"Обозначение {drawing.Number ?? "—"}"),
                SheetText(width - 78, stampY + 13, $"Ревизия {drawing.Revision ?? "—"}"),
                SheetText(width - 173, stampY + 18, $"Автор {drawing.Author ?? "—"}"),
                SheetText(width - 173, stampY + 23, $"{format} · лист {page}/{drawing.Views.Length}")));
    }

    private static string Abbreviate(string text, int limit)
    {
        var runes = text.EnumerateRunes().Take(limit + 1).ToArray();
        return runes.Length <= limit ? text : string.Concat(runes.Take(limit - 1).Select(rune => rune.ToString())) + "…";
    }

    private static XElement SheetText(double x, double y, string text) =>
        S("text", new XAttribute("x", F(x)), new XAttribute("y", F(y)),
            new XAttribute("font-size", "3.1"), new XAttribute("font-family", "sans-serif"),
            new XAttribute("fill", "#243444"), text);

    private static XElement SheetLine(double x1, double y1, double x2, double y2) =>
        S("line", new XAttribute("x1", F(x1)), new XAttribute("y1", F(y1)),
            new XAttribute("x2", F(x2)), new XAttribute("y2", F(y2)),
            new XAttribute("stroke", "#243444"), new XAttribute("stroke-width", "0.25"));

    private static McpException DrawingError(string message) => new("KINEMATIC_REPORT_DRAWING: " + message);
}
