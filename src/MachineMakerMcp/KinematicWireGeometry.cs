using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_wire_edm_geometry", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Генерирует двух- или четырёхосевой черновик WireEDM. XY двигают стол, UV двигают верхнюю направляющую при наличии. " +
        "Возвращает OSD, draftArguments и расчёт прямого отрезка проволоки при заданных координатах.")]
    public static Task<string> GenerateWireEdmGeometry(
        [Description("Имя станка.")] string name,
        [Description("Уровни lowerZ, upperZ, workpieceZ, workpieceThickness (необязательно, растёт по +Z от workpieceZ) и габариты bedWidth, bedDepth, bedHeight, tableWidth, tableDepth, tableThickness, guideDiameter, guideHeight. Все величины в мм.")] JsonElement? dimensions = null,
        [Description("Ходы по адресам X, Y, U, V. Для каждой оси можно задать min, max, home в мм.")] JsonElement? axes = null,
        [Description("Координаты контрольной позы {X?,Y?,U?,V?} в мм. Пропущенные оси принимают положение home.")] JsonElement? positions = null,
        CancellationToken cancellationToken = default,
        [Description("Число осей: 2 для XY с неподвижной верхней направляющей или 4 для XYUV. По умолчанию 4.")] int axisCount = 4) => Run(cancellationToken, () =>
            Task.FromResult(KinematicWireGeometry.Generate(name, dimensions, axes, positions, axisCount, cancellationToken)));
}

internal static class KinematicWireGeometry
{
    internal static object Generate(string name, JsonElement? input, JsonElement? axisInput, JsonElement? positions, int axisCount,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (axisCount is not (2 or 4)) throw new McpException("WIRE_EDM_AXIS_COUNT: expected 2 or 4");
        bool taperAxes = axisCount == 4;
        var empty = JsonSerializer.SerializeToElement(new { });
        var fields = KinematicTree.Fields(input ?? empty, "dimensions", "lowerZ", "upperZ", "workpieceZ",
            "bedWidth", "bedDepth", "bedHeight", "tableWidth", "tableDepth", "tableThickness",
            "guideDiameter", "guideHeight", "workpieceThickness");
        var dimensions = new Dictionary<string, double>();
        double Read(string key, double fallback, double min = 1)
        {
            double value = fields[key].ValueKind == JsonValueKind.Undefined ? fallback :
                KinematicSettings.Number(fields[key], "dimensions." + key);
            if (value < min || value > 100000) throw new McpException("WIRE_EDM_DIMENSION: " + key);
            dimensions.Add(key, value);
            return value;
        }

        double lower = Read("lowerZ", 0, -100000), upper = Read("upperZ", 150, -100000);
        double workpiece = Read("workpieceZ", 40, -100000);
        if (lower >= workpiece || workpiece >= upper) throw new McpException("WIRE_EDM_LEVELS: lowerZ < workpieceZ < upperZ");
        double thickness = fields["workpieceThickness"].ValueKind == JsonValueKind.Undefined
            ? 0 : Read("workpieceThickness", 0, 0.0001);
        if (thickness > upper - workpiece)
            throw new McpException("WIRE_EDM_LEVELS: workpieceZ + workpieceThickness must not exceed upperZ");
        double bedWidth = Read("bedWidth", 650), bedDepth = Read("bedDepth", 550), bedHeight = Read("bedHeight", 90);
        double tableWidth = Read("tableWidth", 400), tableDepth = Read("tableDepth", 320), plate = Read("tableThickness", 20);
        double diameter = Read("guideDiameter", 24), guideHeight = Read("guideHeight", 25);
        string[] addresses = taperAxes ? ["X", "Y", "U", "V"] : ["X", "Y"];
        var limits = KinematicTree.Fields(axisInput ?? empty, "axes", addresses);

        var nodes = new JsonArray();
        JsonObject Add(object spec)
        {
            var node = JsonSerializer.SerializeToNode(spec)!.AsObject();
            nodes.Add(node);
            return node;
        }
        void Axis(string address, string parent, double[] direction, double travel)
        {
            var supplied = limits[address];
            var options = KinematicTree.Fields(supplied.ValueKind == JsonValueKind.Undefined ? empty : supplied,
                "axes." + address, "min", "max", "home");
            double Value(string key, double fallback) => options[key].ValueKind == JsonValueKind.Undefined
                ? fallback : KinematicSettings.Number(options[key], $"axes.{address}.{key}");
            Add(new { id = "Axis" + address, parent, kind = "linear", address, direction,
                min = Value("min", -travel), max = Value("max", travel), home = Value("home", 0) });
        }

        var bed = Add(new { id = "Base", kind = "base" });
        Axis("X", "Base", [1, 0, 0], 150);
        Axis("Y", "AxisX", [0, 1, 0], 100);
        var table = Add(new { id = "Table", parent = "AxisY", kind = "fixed", origin = new[] { 0, 0, workpiece } });
        Add(new { id = "Workpiece", parent = "Table", kind = "workpiece", number = 1 });
        var lowerGuide = Add(new { id = "LowerGuide", parent = "Base", kind = "fixed", origin = new[] { 0, 0, lower } });
        if (taperAxes)
        {
            Axis("U", "Base", [1, 0, 0], 25);
            Axis("V", "AxisU", [0, 1, 0], 25);
        }
        var upperGuide = Add(new { id = "UpperGuide", parent = taperAxes ? "AxisV" : "Base", kind = "fixed", origin = new[] { 0, 0, upper } });
        Add(new { id = "WireHolder", parent = "UpperGuide", kind = "tool", number = 1 });

        JsonElement Definition() => JsonSerializer.SerializeToElement(new { name, group = "WireEDM", nodes, machineDimensions = dimensions });
        var definition = Definition();
        var tree = KinematicTree.ForPreview(definition);
        var frames = KinematicPoses.Solve(tree, positions).ToDictionary(pose => pose.Node.Id, pose => pose.World);
        double[] Point(string id) => [frames[id][3], frames[id][7], frames[id][11]];
        double[] bottom = Point("LowerGuide"), top = Point("UpperGuide"), part = Point("Workpiece");
        double dx = top[0] - bottom[0], dy = top[1] - bottom[1], dz = top[2] - bottom[2];
        double horizontal = double.Hypot(dx, dy), length = double.Hypot(horizontal, dz);
        if (!double.IsFinite(length)) throw new McpException("WIRE_EDM_POSITION");
        double[] AtElevation(double z)
        {
            double ratio = (z - bottom[2]) / dz;
            return [bottom[0] + dx * ratio, bottom[1] + dy * ratio, z];
        }

        double[] intersection = AtElevation(part[2]);
        double[] intersectionInWorkpiece = [intersection[0] - part[0], intersection[1] - part[1], 0];
        if (!intersectionInWorkpiece.All(double.IsFinite)) throw new McpException("WIRE_EDM_POSITION");

        object? workpieceSection = null;
        if (thickness > 0)
        {
            double[] upperIntersection = AtElevation(part[2] + thickness);
            double[] upperInWorkpiece =
                [upperIntersection[0] - part[0], upperIntersection[1] - part[1], thickness];
            if (!upperInWorkpiece.All(double.IsFinite)) throw new McpException("WIRE_EDM_POSITION");
            workpieceSection = new
            {
                lower = intersection, upper = upperIntersection,
                lowerInWorkpiece = intersectionInWorkpiece, upperInWorkpiece = upperInWorkpiece,
                offsetMm = double.Hypot(upperInWorkpiece[0] - intersectionInWorkpiece[0],
                    upperInWorkpiece[1] - intersectionInWorkpiece[1])
            };
        }

        var directory = StepImageDirectory.Create(facets: true);
        var models = new List<object>();
        try
        {
            void Put(JsonObject node, double[] color, Action<KinematicSolidMesh> build)
            {
                token.ThrowIfCancellationRequested();
                var mesh = new KinematicSolidMesh();
                build(mesh);
                byte[] bytes = mesh.Encode(color, token);
                var osd = OsdExchange.Read(bytes, token, out _);
                string nodeId = node["id"]!.GetValue<string>();
                string file = nodeId + ".osd", path = Path.Combine(directory.Path, file);
                string sha256 = OsdTools.Hash(bytes);
                directory.Write(file, bytes, sha256);
                node["image"] = JsonSerializer.SerializeToNode(new { path, sha256, frame = "local" });
                models.Add(new { nodeId, path, sha256, osd.min, osd.max });
            }

            Put(bed, [0.26, 0.34, 0.42], m => m.Box([0, 0, lower - guideHeight - bedHeight / 2],
                [bedWidth, bedDepth, bedHeight]));
            Put(table, [0.34, 0.53, 0.62], m =>
            {
                double rail = Math.Min(tableWidth, tableDepth) / 8;
                double x = (tableWidth - rail) / 2, y = (tableDepth - rail) / 2;
                foreach (int side in new[] { -1, 1 })
                {
                    m.Box([0, side * y, -plate / 2], [tableWidth, rail, plate]);
                    m.Box([side * x, 0, -plate / 2], [rail, tableDepth - 2 * rail, plate]);
                }
            });
            Put(lowerGuide, [0.73, 0.74, 0.77], m => m.Sleeve(diameter / 2, -guideHeight, 0, diameter / 16));
            Put(upperGuide, [0.73, 0.74, 0.77], m => m.Sleeve(diameter / 2, 0, guideHeight, diameter / 16));
            return new
            {
                schema = "mm.wire-edm-geometry/1", units = "mm", axisCount, dimensions, folder = directory.Path, models,
                wire = new
                {
                    lowerEndpoint = bottom, upperEndpoint = top, lengthMm = length,
                    tiltDegFromPositiveZ = Math.Atan2(horizontal, dz) * (180 / Math.PI),
                    intersection, intersectionInWorkpiece, workpieceSection
                },
                draftArguments = new { definition = Definition() }
            };
        }
        catch
        {
            directory.Cleanup();
            throw;
        }
    }
}
