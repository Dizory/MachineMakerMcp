using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_robot_layout", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Собрать последовательную цепь робота по точкам и направлениям осей. " +
        "Возвращает draftArguments для create_kinematic_draft и robotInput для preview_machine_kinematics. " +
        "Использует прямую кинематику, не рассчитывает обратную кинематику и не запускает CAM.")]
    public static string GenerateRobotLayout(
        [Description("Имя робота в definition.")] string name,
        [Description("{base?:{origin?,rotation?,referencePoints?,image?},joints:[{point,direction,address?,kind?,min,max,home?,design?," +
            "control?,channel?,increment?,hasBrake?,scale?,parameterId?,priority?,order?,rapidFeed?,supportShortestPathRotation?,image?,drive?}]," +
            "flange:{point,rotation?,image?},tcp:{origin?,rotation?,number?,channel?,applications?},assembly?}. " +
            "Суставы перечисляются от базы к фланцу. Их point и direction и точка и ориентация фланца заданы " +
            "в общей системе базы в позе design. База задаётся в системе станка, TCP — в системе фланца. " +
            "base.referencePoints:{origin,xPoint,xyPoint} как в calibrate_robot_base задаёт раму вместо origin и rotation. " +
            "Координаты в мм, углы фиксированных XYZ и ходы вращений в градусах. kind rotary по умолчанию или linear. " +
            "Адреса по умолчанию A1, A2 и далее. У rotary допустимо unlimited:true вместо min/max. " +
            "scale задаёт знаковый коэффициент перемещения: для rotary ненулевое число в диапазоне float, для linear 1 или -1. " +
            "image:{path,sha256,frame?,allowEmptyAxis?}. Для общей системы станка задайте machineDesign или machineHome, " +
            "для системы узла используйте local. У оси эта система имеет начало в point и ориентацию базы в позе design. " +
            "drive:{source,ratio,offset?} задаёт зависимость оси от ID другой оси для режима Internal. " +
            "assembly:{parallelJoints23?,connectedJoints34?,connectedJoints46?,connectedJoints56?}. " +
            "jointCouplings:{j23?,j34?,j46?,j56?} заменяет стандартные поправки по флагам для команд панели. " +
            "nativeTcp:{position,rotation,toolLength,toolOrientation?,acceptProfileMapping?,rotationTurns?,tcpProfile?} или {measuredFrame} задаёт TCP для robotProfile. " +
            "Для фирменных WH заполните workpieceOnFlange и fixedTool, оба с measuredFrame. " +
            "Рама заготовки задана во фланце, рама неподвижного инструмента в мировой системе. " +
            "Для неоднозначного профиля передайте измеренную матрицу либо явно примите отображение полей панели. " +
            "Для согласованных внешних осей в режиме Internal добавьте rail:{point,direction,min,max,...} " +
            "и/или positioner:{axes:[{point,direction,kind?,min,max,...}],workpiece:{point,rotation?,number?,channel?}}. " +
            "Оси рельса и позиционера задаются в мировой системе; при наличии рельса base.origin и base.referencePoints заданы в его системе.")]
        JsonElement setup,
        [Description("Режим координат предпросмотра. Internal (по умолчанию) задаёт внутренние координаты. " +
            "Robot6Axes и FanucCobot6 требуют ровно 6 вращательных осей. Palletizing требует, чтобы первые 3 оси были вращательными. " +
            "Для команд панели укажите явные positions. model задаёт преобразование координат суставов.")]
        string model = "Internal",
        [Description("ID встроенного профиля TCP или template из авторского tcpProfile. Геометрия и пределы задаются в setup.")]
        string? robotProfile = null,
        [Description("Указать Cobot6Axes для отдельного archiveArguments с нативным типом .mmm/.mma.")]
        string? archiveClass = null) =>
        JsonSerializer.Serialize(KinematicRobotLayout.Generate(name, setup, model, robotProfile, archiveClass), JsonSerializerOptions.Web);
}

internal static partial class KinematicRobotLayout
{
    internal static object Generate(string name, JsonElement setup, string model, string? robotProfile = null, string? archiveClass = null)
    {
        var fields = KinematicTree.Fields(setup, "setup", "base", "joints", "flange", "tcp", "assembly", "rail", "positioner", "nativeTcp", "jointCouplings", "workpieceOnFlange", "fixedTool");
        var inputJoints = fields["joints"];
        // The root, mounting frame, flange and TCP share the tree's depth budget.
        if (inputJoints.ValueKind != JsonValueKind.Array || inputJoints.GetArrayLength() is < 1 or > 125)
            throw Error("setup.joints", "expected 1 to 125 joints");

        var nodes = new List<Dictionary<string, object?>> { new() { ["id"] = "Base", ["kind"] = "base" } };
        bool hasRail = fields["rail"].ValueKind != JsonValueKind.Undefined;
        bool hasPositioner = fields["positioner"].ValueKind != JsonValueKind.Undefined;
        if (model != "Internal" && (hasRail || hasPositioner))
            throw Error("model", "external axes require Internal coordinates");
        if (hasRail)
            AddAxis(nodes, fields["rail"], "setup.rail", "Rail", "E1", "Base", [0, 0, 0], "linear", requireLinear: true);
        var mounting = Node("RobotBase", "fixed", hasRail ? "Rail" : "Base");
        if (fields["base"].ValueKind != JsonValueKind.Undefined)
        {
            var mountingInput = KinematicTree.Fields(fields["base"], "setup.base", "origin", "rotation", "image", "referencePoints");
            Copy(mounting, mountingInput, "referencePoints");
            if (mountingInput["referencePoints"].ValueKind != JsonValueKind.Undefined)
            {
                if (mounting.ContainsKey("origin") || mounting.ContainsKey("rotation"))
                    throw Error("setup.base", "referencePoints replaces origin and rotation");
                var frame = KinematicRobotBaseCalibration.Calculate(mountingInput["referencePoints"]).Base;
                mounting["origin"] = frame.Origin;
                mounting["rotation"] = frame.Rotation;
            }
        }
        nodes.Add(mounting);

        string parent = "RobotBase";
        double[] parentPoint = [0, 0, 0];
        int jointIndex = 0;
        foreach (var input in inputJoints.EnumerateArray())
        {
            string context = FormattableString.Invariant($"setup.joints[{jointIndex}]");
            string id = FormattableString.Invariant($"Joint{++jointIndex}");
            parentPoint = AddAxis(nodes, input, context, id, FormattableString.Invariant($"A{jointIndex}"),
                parent, parentPoint, "rotary");
            parent = id;
        }

        var flange = KinematicTree.Fields(fields["flange"], "setup.flange", "point", "rotation", "image");
        var flangeNode = Node("Flange", "fixed", parent);
        flangeNode["origin"] = Offset(Point(flange["point"], "setup.flange.point"), parentPoint, "setup.flange.point");
        Copy(flangeNode, flange, "point");
        nodes.Add(flangeNode);

        bool workpieceRobot = robotProfile != null && KinematicStandard.IsWorkpieceRobot(robotProfile);
        string toolId = workpieceRobot ? "FixedTool" : "TCP";
        string? workpieceId = workpieceRobot ? "FlangeWorkpiece" : hasPositioner ? "Workpiece" : null;
        Dictionary<string, object?> toolNode;
        if (workpieceRobot)
        {
            if (hasPositioner || fields["tcp"].ValueKind != JsonValueKind.Undefined ||
                fields["nativeTcp"].ValueKind != JsonValueKind.Undefined)
                throw Error("setup", "WH uses workpieceOnFlange and fixedTool in place of tcp, nativeTcp and positioner");
            nodes.Add(MeasuredHolder(fields["workpieceOnFlange"], workpieceId!, "workpiece", "Flange", "setup.workpieceOnFlange"));
            toolNode = MeasuredHolder(fields["fixedTool"], toolId, "tool", "Base", "setup.fixedTool");
        }
        else
        {
            if (fields["workpieceOnFlange"].ValueKind != JsonValueKind.Undefined ||
                fields["fixedTool"].ValueKind != JsonValueKind.Undefined)
                throw Error("setup", "workpieceOnFlange and fixedTool require a WH robotProfile");
            toolNode = Node(toolId, "tool", "Flange");
            toolNode["number"] = 1;
            if (fields["tcp"].ValueKind != JsonValueKind.Undefined)
                Copy(toolNode, KinematicTree.Fields(fields["tcp"], "setup.tcp", "origin", "rotation", "number", "channel", "applications"));
            ApplyRobotProfile(toolNode, robotProfile, fields["nativeTcp"]);
        }
        nodes.Add(toolNode);
        if (hasPositioner)
            AddPositioner(nodes, fields["positioner"], hasRail);

        var definition = new Dictionary<string, object?> { ["name"] = name, ["group"] = "Robot", ["nodes"] = nodes };
        if (fields["assembly"].ValueKind != JsonValueKind.Undefined) definition["assembly"] = fields["assembly"];
        if (workpieceId != null)
            definition["submachines"] = new[]
            {
                new { id = "CoordinatedRobot", toolNode = toolId, workpieceNode = workpieceId,
                    channel = toolNode.GetValueOrDefault("channel", 1) }
            };
        var draftDefinition = JsonSerializer.SerializeToElement(definition);
        var tree = KinematicTree.ForPreview(draftDefinition);
        var axes = tree.Nodes.Where(node => node.IsMotion).ToArray();
        var robotAxes = axes.Where(axis => axis.Id.StartsWith("Joint", StringComparison.Ordinal)).ToArray();
        if (archiveClass != null && (archiveClass != "Cobot6Axes" || hasRail || hasPositioner ||
            robotAxes.Length != 6 || robotAxes.Any(axis => axis.Kind != "rotary" || axis.Drive != null)))
            throw Error("archiveClass", "Cobot6Axes requires six independent revolute joints and no external axes");
        if (model != "Internal" && axes.Any(axis => axis.Drive != null))
            throw Error("model", "explicit drives require Internal coordinates");
        var robotInput = PreviewInput(model, robotAxes, fields["jointCouplings"]);
        var layout = new
        {
            schema = "mm.robot-layout/1",
            robotProfile,
            baseNode = "RobotBase",
            joints = robotAxes.Select(axis => new { axis.Id, axis.Address }),
            flangeNode = "Flange",
            tcpNode = workpieceRobot ? null : toolId,
            fixedToolNode = workpieceRobot ? toolId : null,
            draftArguments = new { definition = draftDefinition },
            robotInput,
            railNode = hasRail ? "Rail" : null,
            workpieceNode = workpieceId,
            externalAxes = axes.Except(robotAxes).Select(axis => new { axis.Id, axis.Address }),
            coordinatedAxes = axes.Where(CanSolve).Select(axis => axis.Address!).ToArray()
        };
        // Clients use the presence of archiveArguments to offer a native
        // archive. Keep the explicit tree contract unchanged for other robots.
        if (archiveClass == null) return layout;
        var result = JsonSerializer.SerializeToNode(layout, JsonSerializerOptions.Web)!.AsObject();
        definition["robotClass"] = archiveClass;
        result["archiveArguments"] = JsonSerializer.SerializeToNode(new { definition }, JsonSerializerOptions.Web);
        return result;
    }

    internal static bool CanSolve(KinematicNode axis) => axis.Address != null && axis.Stations == null &&
        axis.Control != "Indexed" && axis.Min < axis.Max;

    private static double[] AddAxis(List<Dictionary<string, object?>> nodes, JsonElement input, string context,
        string id, string address, string parent, double[] parentPoint, string defaultKind, bool requireLinear = false)
    {
        var joint = KinematicTree.Fields(input, context, "point", "direction", "address", "kind",
            "min", "max", "unlimited", "home", "design", "control", "channel", "increment", "hasBrake", "scale",
            "parameterId", "priority", "order", "rapidFeed", "supportShortestPathRotation", "image", "drive");
        string kind = KinematicTree.ReadText(joint["kind"], context + ".kind", defaultKind);
        if (kind is not ("rotary" or "linear") || requireLinear && kind != "linear")
            throw Error(context + ".kind", requireLinear ? "expected linear" : "expected rotary or linear");
        var point = Point(joint["point"], context + ".point");
        var node = Node(id, kind, parent);
        if (joint["drive"].ValueKind == JsonValueKind.Undefined)
            node["address"] = address;
        node["origin"] = Offset(point, parentPoint, context + ".point");
        Copy(node, joint, "point", "kind");
        nodes.Add(node);
        return point;
    }

    private static void AddPositioner(List<Dictionary<string, object?>> nodes, JsonElement input, bool hasRail)
    {
        const string context = "setup.positioner";
        var fields = KinematicTree.Fields(input, context, "axes", "workpiece");
        if (fields["axes"].ValueKind != JsonValueKind.Array || fields["axes"].GetArrayLength() is < 1 or > 126)
            throw Error(context + ".axes", "expected 1 to 126 axes");
        string parent = "Base";
        double[] parentPoint = [0, 0, 0];
        int index = 0;
        foreach (var axis in fields["axes"].EnumerateArray())
        {
            string id = FormattableString.Invariant($"External{index + 1}");
            parentPoint = AddAxis(nodes, axis, FormattableString.Invariant($"{context}.axes[{index}]"), id,
                FormattableString.Invariant($"E{++index + (hasRail ? 1 : 0)}"), parent, parentPoint, "rotary");
            parent = id;
        }
        var holder = KinematicTree.Fields(fields["workpiece"], context + ".workpiece", "point", "rotation", "number", "channel");
        var workpiece = Node("Workpiece", "workpiece", parent);
        workpiece["number"] = 1;
        workpiece["origin"] = Offset(Point(holder["point"], context + ".workpiece.point"), parentPoint, context + ".workpiece.point");
        Copy(workpiece, holder, "point");
        nodes.Add(workpiece);
    }

    private static object PreviewInput(string model, KinematicNode[] axes, JsonElement couplings)
    {
        if (model == "Internal")
        {
            if (couplings.ValueKind != JsonValueKind.Undefined)
                throw Error("setup.jointCouplings", "panel coordinates are required");
            return new { model };
        }
        int rotaryCount = model switch
        {
            "Robot6Axes" or "FanucCobot6" when axes.Length == 6 => 6,
            "Robot6Axes" or "FanucCobot6" => throw Error("model", $"{model} requires exactly six rotary joints"),
            "Palletizing" => 3,
            _ => throw Error("model", "expected Internal, Robot6Axes, FanucCobot6 or Palletizing")
        };
        if (axes.Length < rotaryCount || axes.Take(rotaryCount).Any(axis => axis.Kind != "rotary"))
            throw Error("model", $"{model} requires its first {rotaryCount} joints to be rotary");
        var addresses = axes.Take(rotaryCount).Select(axis => axis.Address).ToArray();
        if (couplings.ValueKind == JsonValueKind.Undefined) return new { model, addresses };
        OsdTools.ReadRobotCouplings(couplings, rotaryCount);
        return new { model, addresses, couplings };
    }

    private static Dictionary<string, object?> Node(string id, string kind, string parent) =>
        new() { ["id"] = id, ["kind"] = kind, ["parent"] = parent };

    private static void Copy(Dictionary<string, object?> target, Dictionary<string, JsonElement> source,
        params string[] excluded)
    {
        foreach (var (key, value) in source)
            if (value.ValueKind != JsonValueKind.Undefined && !excluded.Contains(key)) target[key] = value;
    }

    private static double[] Point(JsonElement input, string context)
    {
        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() != 3)
            throw Error(context, "expected three finite coordinates");
        return input.EnumerateArray().Select(value =>
            value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && double.IsFinite(number)
                ? number : throw Error(context, "expected three finite coordinates")).ToArray();
    }

    private static double[] Offset(double[] point, double[] parent, string context)
    {
        // Each joint's authored frame remains aligned with the base at design.
        double[] result = [point[0] - parent[0], point[1] - parent[1], point[2] - parent[2]];
        if (result.Any(v => !double.IsFinite(v))) throw Error(context, "relative offset exceeds the numeric range");
        return result;
    }

    private static McpException Error(string context, string detail) => new($"KINEMATIC_ROBOT_LAYOUT: {context}: {detail}");
}
