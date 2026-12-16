using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_workpiece_positioner", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Создать одно- или двухосевой позиционер заготовки с параметрическими OSD основания, планшайбы и люльки. " +
         "Возвращает draftArguments для create_kinematic_draft. Съёмный вариант использует обычный селектор equipment.")]
    public static string GenerateWorkpiecePositioner(
        [Description("{dimensions:{baseSize:[x,y,z],tableDiameter,tableThickness,cradleSize?:[x,y,z],cradleWallThickness?}," +
            "table,cradle?,holder:{number,origin?,rotation?,defaultClampId?},submachine?}. Размеры от 0,001 до 10000 мм. " +
            "Для двух осей задайте cradle и оба размера люльки. Оси table и cradle: {address,min,max} или {address,unlimited:true}, " +
            "а также direction?,origin?,home?,design?,control?,channel?,increment?,hasBrake?,scale?,parameterId?,supportShortestPathRotation?. " +
            "Ходы в градусах. Направления по умолчанию +Z для table и +X для cradle. Для двух осей origin нужен у обеих осей. " +
            "В одноосевом варианте table.origin по умолчанию [0,0,baseSize[2]]. Координаты осей в системе родителя. " +
            "Основание растёт в +Z от монтажной плоскости. Люлька открыта по +Z, её стенки расположены по ±X, " +
            "верх стенок проходит через центр наклона. Планшайба растёт вдоль table.direction. " +
            "Координаты holder заданы от центра верхнего торца планшайбы в мм, +Z вдоль оси планшайбы, rotation в градусах XYZ. " +
            "Для рабочего сочетания с существующим инструментом задайте submachine:{toolNode,id?,caption?,channel?,xAxis?,yAxis?,zAxis?}. " +
            "Для двух осей создаётся SubMachine5x с r1Axis на люльке и r2Axis на планшайбе. " +
            "native:true включает селектор с типом RotaryTable1Axis или RotaryTable2Axes.")]
        JsonElement setup,
        [Description("Явное definition с nodes. Без него возвращается самостоятельное дерево группы Milling.")]
        JsonElement? definition = null,
        [Description("ID основания и префикс ID осей, держателя и оборудования.")] string id = "Positioner",
        [Description("ID родительского узла. При создании самостоятельного дерева используйте Base.")] string parent = "Base",
        [Description("Положение основания в системе parent, мм. По умолчанию [0,0,0].")] double[]? origin = null,
        [Description("Углы основания [rx,ry,rz] в градусах в системе parent.")] double[]? rotation = null,
        [Description("Добавить фиксированную точку монтажа с селектором и пустым вариантом. Позиционер выбран по умолчанию.")]
        bool removable = false,
        CancellationToken cancellationToken = default) =>
        JsonSerializer.Serialize(KinematicPositioner.Generate(setup, definition, id, parent, origin, rotation, removable,
            cancellationToken), JsonSerializerOptions.Web);
}

internal static class KinematicPositioner
{
    internal static object Generate(JsonElement setup, JsonElement? definition, string id, string parent,
        double[]? origin, double[]? rotation, bool removable, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        KinematicTree.CheckId(id, "positioner.id");
        var fields = KinematicTree.Fields(setup, "setup", "dimensions", "table", "cradle", "holder", "submachine", "native");
        bool native = fields["native"].ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.False => false,
            JsonValueKind.True => true,
            _ => throw Error("setup.native ожидает логическое значение.")
        };
        removable |= native;
        bool hasCradle = fields["cradle"].ValueKind != JsonValueKind.Undefined;
        var dimensions = KinematicTree.Fields(fields["dimensions"], "setup.dimensions",
            "baseSize", "tableDiameter", "tableThickness", "cradleSize", "cradleWallThickness");
        double[] baseSize = Size(dimensions["baseSize"], "baseSize");
        double diameter = Length(dimensions["tableDiameter"], "tableDiameter");
        double thickness = Length(dimensions["tableThickness"], "tableThickness");

        var baseModel = new KinematicSolidMesh();
        baseModel.Box([0, 0, baseSize[2] / 2], baseSize);
        var tableModel = new KinematicSolidMesh();
        tableModel.Sleeve(diameter / 2, native ? 0 : -thickness, native ? thickness : 0);
        KinematicSolidMesh? cradleModel = null;
        if (hasCradle)
        {
            double[] size = Size(dimensions["cradleSize"], "cradleSize");
            double wall = Length(dimensions["cradleWallThickness"], "cradleWallThickness");
            double span = size[0] - 2 * wall;
            if (span < 0.001 || wall >= size[2])
                throw Error("cradleWallThickness должна оставлять проём по X не менее 0,001 мм и быть меньше высоты люльки.");
            double side = (size[0] - wall) / 2;
            cradleModel = new KinematicSolidMesh();
            cradleModel.Box([-side, 0, -size[2] / 2], [wall, size[1], size[2]]);
            cradleModel.Box([side, 0, -size[2] / 2], [wall, size[1], size[2]]);
            cradleModel.Box([0, 0, -size[2] + wall / 2], [span, size[1], wall]);
        }
        else if (dimensions["cradleSize"].ValueKind != JsonValueKind.Undefined ||
                 dimensions["cradleWallThickness"].ValueKind != JsonValueKind.Undefined)
            throw Error("Размеры люльки применимы только вместе с осью setup.cradle.");

        var source = definition ?? JsonSerializer.SerializeToElement(new
        {
            name = id,
            nodes = new[] { new { id = "Base", kind = "base" } }
        });
        if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty("nodes", out var sourceNodes) ||
            sourceNodes.ValueKind != JsonValueKind.Array)
            throw Error("Ожидается явное definition с массивом nodes.");

        string tableId = id + "Table", faceId = id + "Face", cradleId = id + "Cradle", holderId = id + "Workpiece";
        var output = JsonNode.Parse(source.GetRawText())!.AsObject();
        var nodes = output["nodes"]!.AsArray();
        var mounting = Node(id, "fixed", parent);
        mounting["origin"] = JsonSerializer.SerializeToNode(origin ?? [0, 0, 0]);
        mounting["rotation"] = JsonSerializer.SerializeToNode(rotation ?? [0, 0, 0]);
        if (removable)
        {
            // Equipment mounting matrices are relative to the fixed connector, even beneath a rotary parent.
            string connector = id + "Mount", selector = id + "Selector", empty = id + "Empty";
            mounting["id"] = connector;
            nodes.Add(mounting);
            mounting = Node(id, "fixed", connector);
            GetArray(output, "equipment").Add(JsonSerializer.SerializeToNode(new
            {
                connector, selector, emptyNode = empty, branches = new[] { id }, activeNode = id,
                mechanism = native ? hasCradle ? "RotaryTable2Axes" : "RotaryTable1Axis" : "MachineEquipment"
            }));
        }
        nodes.Add(mounting);

        JsonObject? cradle = null;
        if (hasCradle)
        {
            cradle = Axis(fields["cradle"], "setup.cradle", cradleId, id, [1, 0, 0], null);
            nodes.Add(cradle);
        }
        var table = Axis(fields["table"], "setup.table", tableId, hasCradle ? cradleId : id, [0, 0, 1],
            hasCradle ? null : [0, 0, baseSize[2]]);
        nodes.Add(table);
        var face = Node(faceId, "fixed", tableId);
        nodes.Add(face);
        var holder = Node(holderId, "workpiece", faceId);
        CopyFields(holder, fields["holder"], "setup.holder", "number", "origin", "rotation", "defaultClampId");
        nodes.Add(holder);

        var tree = KinematicTree.Parse(JsonSerializer.SerializeToElement(output));
        var tableNode = tree.Nodes.Single(node => node.Id == tableId);
        double[] basis = KinematicXml.Basis(tableNode);
        face["origin"] = JsonSerializer.SerializeToNode(tableNode.Direction.Select(v => v * thickness).ToArray());
        // Basis aligns the face normal with the rotary axis. Fixed node Euler order is Rz * Ry * Rx.
        double cosY = double.Hypot(basis[0], basis[4]);
        const double degrees = 180 / Math.PI;
        face["rotation"] = JsonSerializer.SerializeToNode(new[]
        {
            Math.Atan2(cosY > 1e-12 ? basis[9] : -basis[6], cosY > 1e-12 ? basis[10] : basis[5]) * degrees,
            Math.Atan2(-basis[8], cosY) * degrees,
            cosY > 1e-12 ? Math.Atan2(basis[4], basis[0]) * degrees : 0
        });

        if (fields["submachine"].ValueKind != JsonValueKind.Undefined)
        {
            var submachine = new JsonObject { ["id"] = id + "Setup", ["channel"] = tableNode.Channel };
            CopyFields(submachine, fields["submachine"], "setup.submachine",
                "id", "caption", "channel", "toolNode", "xAxis", "yAxis", "zAxis");
            string tool = KinematicTree.ReadText(JsonSerializer.SerializeToElement(submachine["toolNode"]), "setup.submachine.toolNode");
            if (!tree.Nodes.Any(node => node.Id == tool && node.Kind == "tool"))
                throw Error("setup.submachine.toolNode должен указывать на держатель инструмента в definition.");
            submachine["workpieceNode"] = holderId;
            if (hasCradle)
            {
                submachine["type"] = "SubMachine5x";
                submachine["r1Axis"] = cradleId;
                submachine["r2Axis"] = tableId;
            }
            GetArray(output, "submachines").Add(submachine);
        }
        _ = KinematicTree.ForPreview(JsonSerializer.SerializeToElement(output));

        var folder = StepImageDirectory.Create(facets: true);
        try
        {
            var models = new List<object>(hasCradle ? 3 : 2);
            Save(mounting, baseModel, [0.36, 0.42, 0.48]);
            if (cradle != null) Save(cradle, cradleModel!, [0.54, 0.61, 0.67]);
            // MM19 restores a fixed number of joints on its rotary-table classes.
            // The final joint owns the table image even though MCP also exposes a face frame.
            Save(native ? table : face, tableModel, [0.71, 0.75, 0.80], native ? basis : null);
            token.ThrowIfCancellationRequested();
            return new
            {
                schema = "mm.workpiece-positioner/1", folder = folder.Path, models,
                branchRoot = id, workpieceNode = holderId,
                recipe = new { setup, definition = source, id, parent, origin, rotation, removable },
                cellConnectors = KinematicCell.GeneratorInlet(tree, parent, removable ? id + "Mount" : id, "positioner")
                    .Append(new { id = "Fixture", node = faceId, kind = "fixture", role = "out" }).ToArray(),
                rotaryAxes = hasCradle ? new[] { cradleId, tableId } : new[] { tableId },
                draftArguments = new { definition = JsonSerializer.SerializeToElement(output) }
            };

            void Save(JsonObject node, KinematicSolidMesh mesh, double[] color, double[]? transform = null)
            {
                string nodeId = node["id"]!.GetValue<string>();
                var bytes = mesh.Encode(color, token, transform);
                string file = nodeId + ".osd", path = Path.Combine(folder.Path, file);
                string sha256 = OsdTools.Hash(bytes);
                folder.Write(file, bytes, sha256);
                node["image"] = JsonSerializer.SerializeToNode(new { path, sha256, frame = "local" });
                models.Add(new { nodeId, path, sha256 });
            }
        }
        catch
        {
            folder.Cleanup();
            throw;
        }
    }

    private static JsonObject Axis(JsonElement input, string path, string id, string parent,
        double[] direction, double[]? defaultOrigin)
    {
        var axis = Node(id, "rotary", parent);
        axis["direction"] = JsonSerializer.SerializeToNode(direction);
        CopyFields(axis, input, path, "address", "direction", "origin", "min", "max", "unlimited", "home", "design",
            "control", "channel", "increment", "hasBrake", "scale", "parameterId", "supportShortestPathRotation");
        if (!axis.TryGetPropertyValue("origin", out var origin))
        {
            if (defaultOrigin == null) throw Error(path + ".origin обязателен для двух осей.");
            axis["origin"] = JsonSerializer.SerializeToNode(defaultOrigin);
        }
        else if (origin is not JsonArray values || values.Any(value => value?.GetValueKind() != JsonValueKind.Number))
            throw Error(path + ".origin должен содержать числовые координаты центра оси.");
        return axis;
    }

    private static JsonObject Node(string id, string kind, string parent) =>
        new() { ["id"] = id, ["kind"] = kind, ["parent"] = parent };

    private static void CopyFields(JsonObject output, JsonElement source, string path, params string[] keys)
    {
        foreach (var (key, value) in KinematicTree.Fields(source, path, keys))
            if (value.ValueKind != JsonValueKind.Undefined)
                output[key] = JsonNode.Parse(value.GetRawText());
    }

    private static JsonArray GetArray(JsonObject output, string key)
    {
        if (!output.ContainsKey(key)) output[key] = new JsonArray();
        return output[key] as JsonArray ?? throw Error("definition." + key + " должен быть массивом.");
    }

    private static double[] Size(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
            throw Error("setup.dimensions." + name + " должен содержать три размера.");
        return value.EnumerateArray().Select(v => Length(v, name)).ToArray();
    }

    private static double Length(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double n) && n is >= 0.001 and <= 10000
            ? n : throw Error("setup.dimensions." + name + " должен быть числом от 0,001 до 10000 мм.");

    private static McpException Error(string message) => new("KINEMATIC_POSITIONER: " + message);
}
