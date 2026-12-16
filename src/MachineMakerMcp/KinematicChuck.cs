using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using System.Globalization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_lathe_chuck", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Создать параметрический токарный патрон с подвижными кулачками и локальными OSD. " +
        "Возвращает draftArguments для create_kinematic_draft. Вращение наследуется от родительского узла.")]
    public static Task<string> GenerateLatheChuck(
        [Description("Обязательные размеры в мм: bodyDiameter, bodyLength, boreDiameter (0 для сплошного корпуса), " +
            "jawCount (целое 2–8), jawInnerRadius (от оси до зажимной плоскости в закрытой позе), " +
            "jawLength (радиально), jawWidth (по касательной), jawHeight (по оси патрона), jawTravel (радиальный ход одного кулачка). " +
            "Положительные размеры от 0,001 до 10000 мм. " +
            "phaseAngle задаёт угол первого кулачка от +X вокруг +Z в градусах, по умолчанию 0.")] JsonElement dimensions,
        [Description("ID корпуса. ID кулачков образуются добавлением Jaw1, Jaw2 и далее.")] string id = "Chuck",
        [Description("Адрес общего ручного хода, по умолчанию первый свободный из ChuckJaw, ChuckJaw2 и далее. " +
            "0 соответствует минимальному зажимному радиусу, jawTravel разводит кулачки на полный ход.")]
        string? address = null,
        [Description("Объект definition с nodes либо с name, template явной машины, images и правками. Без него создаётся отдельное дерево Turning. Существующую геометрию родителя не заменяет.")]
        JsonElement? definition = null,
        [Description("ID родительского узла корпуса. В режиме template укажите ID или путь Schema/… к месту установки. Для nodes по умолчанию Base.")] string parent = "Base",
        [Description("Координаты переднего торца корпуса [x,y,z] в системе parent, мм. По умолчанию [0,0,0].")]
        double[]? origin = null,
        [Description("Фиксированные углы [rx,ry,rz] в градусах в системе parent. Корпус уходит в местный −Z, кулачки в +Z.")]
        double[]? rotation = null,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        KinematicChuck.Mount? mount = null;
        if (definition is { ValueKind: JsonValueKind.Object } source && source.TryGetProperty("template", out _))
        {
            var plan = await PrepareKinematics(source, "ChuckMount", Guid.Empty, false, cancellationToken, framesOnly: true);
            if (plan.XmlType != "AbstractMachine" || !source.TryGetProperty("name", out _))
                throw new McpException("KINEMATIC_CHUCK: expected name and explicit machine template");
            var machine = plan.Doc.Root!.Element("SCType")!;
            var schema = machine.Element("Schema")!;
            var node = parent == "Schema" ? schema : parent.Contains('/') ? BranchAtPath(schema, parent) :
                schema.Descendants().Where(n => IsBranchElement(n) && KinematicCollisions.Id(n) == parent)
                    .Take(2).ToArray() is [var match] ? match : null;
            if (node == null) throw new McpException("KINEMATIC_CHUCK: missing or ambiguous template parent " + parent);
            var axis = node.AncestorsAndSelf().FirstOrDefault(n => n.Element("ParameterName") != null);
            int channel = 1;
            if (axis?.Element("Channel") is { } field &&
                !int.TryParse((string?)field.Attribute("DefaultValue"), NumberStyles.None, CultureInfo.InvariantCulture, out channel))
                throw new McpException("KINEMATIC_CHUCK: invalid spindle channel");
            var addresses = machine.Element("MachineStateParameters")!.Elements().Elements("Address")
                .Select(e => (string?)e.Attribute("DefaultValue")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            mount = new(channel, addresses, async edited =>
            {
                _ = await PrepareKinematics(edited, "ChuckMount", Guid.Empty, false, cancellationToken, framesOnly: true);
            });
        }
        return await KinematicChuck.Generate(dimensions, id, address, definition, parent, origin, rotation, mount, cancellationToken);
    });
}

internal static class KinematicChuck
{
    private const int BodySegments = 64;

    internal sealed record Dimensions(double BodyDiameter, double BodyLength, double BoreDiameter,
        int JawCount, double JawInnerRadius, double JawLength, double JawWidth, double JawHeight,
        double JawTravel, double PhaseAngle);

    private sealed record Model(string NodeId, string Path, string Sha256, double[]? Min, double[]? Max,
        int SurfaceVertices);

    internal sealed record Mount(int Channel, HashSet<string?> Addresses, Func<JsonElement, Task> Validate);

    internal static async Task<object> Generate(JsonElement input, string id, string? address, JsonElement? definition,
        string parent, double[]? origin, double[]? rotation, Mount? mount, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var dimensions = ReadDimensions(input);
        KinematicTree.CheckId(id, "chuck.id");
        CheckFrame(origin, "origin");
        CheckFrame(rotation, "rotation");
        var source = mount == null && definition.HasValue ? definition.Value : JsonSerializer.SerializeToElement(new
        {
            name = id,
            group = "Turning",
            nodes = new[] { new { id = "Base", kind = "base" } }
        });
        var tree = KinematicTree.Parse(source);
        var byId = tree.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        string localParent = mount == null ? parent : "Base";
        if (!byId.TryGetValue(localParent, out var owner) || owner.Kind is "tool" or "workpiece")
            throw Error("parent", "укажите ID существующего узла, к которому можно добавить дочерний узел");

        var occupied = mount?.Addresses ?? tree.Nodes.SelectMany(node => new[] { node.Address, node.Drive?.OutputAddress })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string commandAddress = address ?? "ChuckJaw";
        if (address == null)
            for (int suffix = 2; occupied.Contains(commandAddress); suffix++)
                commandAddress = FormattableString.Invariant($"ChuckJaw{suffix}");
        while (!owner.IsMotion && owner.Parent is { } ancestor)
            owner = byId[ancestor];
        int channel = mount?.Channel ?? (owner.IsMotion ? owner.Channel : 1);

        var result = JsonNode.Parse(source.GetRawText())!.AsObject();
        var nodes = result["nodes"]!.AsArray();
        var body = new JsonObject
        {
            ["id"] = id, ["kind"] = "fixed", ["parent"] = localParent,
            ["origin"] = JsonSerializer.SerializeToNode(origin ?? [0, 0, 0]),
            ["rotation"] = JsonSerializer.SerializeToNode(rotation ?? [0, 0, 0])
        };
        nodes.Add(body);
        var jaws = AddJaws(nodes, id, dimensions, commandAddress, channel);
        // Validate the merged tree before creating any files, including node and address collisions.
        _ = KinematicTree.ForPreview(JsonSerializer.SerializeToElement(result));
        JsonObject? bindings = null;
        if (mount != null)
        {
            result = JsonNode.Parse(definition!.Value.GetRawText())!.AsObject();
            result["edits"] ??= new JsonArray();
            result["images"] ??= new JsonObject();
            if (result["edits"] is not JsonArray edits || result["images"] is not JsonObject images)
                throw Error("definition", "expected edits array and images object");
            bindings = images;
            nodes.RemoveAt(0);
            edits.Add(new JsonObject { ["op"] = "add", ["parent"] = parent, ["nodes"] = nodes.DeepClone() });
            foreach (var item in nodes)
            {
                string key = item!["id"]!.GetValue<string>();
                if (images.ContainsKey(key)) throw Error("images", "duplicate binding " + key);
                edits.Add(new JsonObject { ["op"] = "image", ["id"] = key, ["enabled"] = true });
            }
            await mount.Validate(JsonSerializer.SerializeToElement(result));
        }
        token.ThrowIfCancellationRequested();
        var directory = StepImageDirectory.Create(facets: true);
        try
        {
            var models = new List<Model>(jaws.Length + 1);
            void Save(string nodeId, JsonObject node, KinematicSolidMesh mesh, double[] color)
            {
                byte[] bytes = mesh.Encode(color, token);
                var osd = OsdExchange.Read(bytes, token, out _);
                string file = nodeId + ".osd", path = Path.Combine(directory.Path, file);
                string sha256 = OsdTools.Hash(bytes);
                directory.Write(file, bytes, sha256);
                var pin = JsonSerializer.SerializeToNode(new { path, sha256, frame = "local" });
                if (bindings == null) node["image"] = pin;
                else bindings.Add(nodeId, pin);
                models.Add(new(nodeId, path, sha256, osd.min, osd.max, osd.surfaceVertices));
            }

            var bodyMesh = new KinematicSolidMesh();
            bodyMesh.Sleeve(dimensions.BodyDiameter / 2, -dimensions.BodyLength, 0,
                dimensions.BoreDiameter / 2, BodySegments);
            Save(id, body, bodyMesh, [0.56, 0.61, 0.67]);
            foreach (var (jawId, angle, node) in jaws)
            {
                var mesh = new KinematicSolidMesh();
                mesh.Box([0, 0, 0], [dimensions.JawLength, dimensions.JawWidth, dimensions.JawHeight], angle);
                Save(jawId, node, mesh, [0.76, 0.79, 0.82]);
            }

            token.ThrowIfCancellationRequested();
            return new
            {
                schema = "mm.lathe-chuck/1", units = "mm", dimensions, folder = directory.Path, models,
                command = new { address = commandAddress, channel, source = jaws[0].Id, min = 0, max = dimensions.JawTravel },
                draftArguments = new { definition = JsonSerializer.SerializeToElement(result) },
                notes = new[] { "Упрощённая геометрия корпуса и кулачков. Привод зажима, усилие и столкновения не проверялись." }
            };
        }
        catch
        {
            directory.Cleanup();
            throw;
        }
    }

    internal static (string Id, double Angle, JsonObject Node)[] AddJaws(JsonArray nodes, string id,
        Dimensions dimensions, string commandAddress, int channel)
    {
        string axisId = id + "Jaw1";
        var jaws = new (string Id, double Angle, JsonObject Node)[dimensions.JawCount];
        double centerRadius = dimensions.JawInnerRadius + dimensions.JawLength / 2;
        double z = dimensions.JawHeight / 2;
        double phase = dimensions.PhaseAngle * (Math.PI / 180);
        for (int i = 0; i < jaws.Length; i++)
        {
            double angle = phase + Math.Tau * i / jaws.Length;
            var (sin, cos) = Math.SinCos(angle);
            string jawId = FormattableString.Invariant($"{id}Jaw{i + 1}");
            var jaw = new JsonObject
            {
                ["id"] = jawId, ["kind"] = "linear", ["parent"] = id,
                ["origin"] = JsonSerializer.SerializeToNode(new[] { centerRadius * cos, centerRadius * sin, z }),
                ["direction"] = JsonSerializer.SerializeToNode(new[] { cos, sin, 0d }),
                ["min"] = 0, ["max"] = dimensions.JawTravel
            };
            if (i == 0)
            {
                jaw["address"] = commandAddress;
                jaw["control"] = "Manual";
                jaw["channel"] = channel;
            }
            else jaw["drive"] = JsonSerializer.SerializeToNode(new { source = axisId, ratio = 1 });
            nodes.Add(jaw);
            jaws[i] = (jawId, angle, jaw);
        }
        return jaws;
    }

    internal static Dimensions ReadDimensions(JsonElement input)
    {
        var fields = KinematicTree.Fields(input, "dimensions", "bodyDiameter", "bodyLength", "boreDiameter",
            "jawCount", "jawInnerRadius", "jawLength", "jawWidth", "jawHeight", "jawTravel", "phaseAngle");
        double Length(string key, double min = 0.001)
        {
            double value = KinematicSettings.Number(fields[key], "dimensions." + key);
            if (value < min || value > 10000)
                throw Error("dimensions." + key, "размер вне поддерживаемого диапазона в мм");
            return value;
        }

        var count = fields["jawCount"];
        if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out int jawCount) || jawCount is < 2 or > 8)
            throw Error("dimensions.jawCount", "ожидается целое число от 2 до 8");
        double phase = fields["phaseAngle"].ValueKind == JsonValueKind.Undefined ? 0 :
            Math.IEEERemainder(KinematicSettings.Number(fields["phaseAngle"], "dimensions.phaseAngle"), 360);
        var dimensions = new Dimensions(Length("bodyDiameter"), Length("bodyLength"), Length("boreDiameter", 0),
            jawCount, Length("jawInnerRadius"), Length("jawLength"), Length("jawWidth"), Length("jawHeight"),
            Length("jawTravel"), phase);
        double radius = dimensions.BodyDiameter / 2;
        if (dimensions.BoreDiameter / 2 > radius - 0.001 || dimensions.BoreDiameter is > 0 and < 0.001)
            throw Error("dimensions.boreDiameter", "нужна стенка корпуса толщиной от 0,001 мм и отверстие от 0,001 мм или 0");
        if (dimensions.JawInnerRadius + dimensions.JawTravel >= radius * Math.Cos(Math.PI / BodySegments) ||
            dimensions.JawInnerRadius + dimensions.JawLength <= dimensions.BoreDiameter / 2)
            throw Error("dimensions", "кулачки должны опираться на торец корпуса по всему ходу");
        if (jawCount > 2 && dimensions.JawWidth / 2 >= dimensions.JawInnerRadius * Math.Tan(Math.PI / jawCount))
            throw Error("dimensions.jawWidth", "соседние кулачки пересекаются или касаются в закрытой позе");
        return dimensions;
    }

    private static void CheckFrame(double[]? vector, string key)
    {
        if (vector != null && (vector.Length != 3 || vector.Any(value => !float.IsFinite((float)value))))
            throw Error(key, "ожидаются три конечных числа в диапазоне MachineCore");
    }

    private static McpException Error(string key, string reason) => new($"KINEMATIC_CHUCK: {key}: {reason}");
}
