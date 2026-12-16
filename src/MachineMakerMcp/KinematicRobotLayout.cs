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
            "assembly:{parallelJoints23?,connectedJoints34?,connectedJoints46?,connectedJoints56?}.")]
        JsonElement setup,
        [Description("Режим координат предпросмотра. Internal (по умолчанию) задаёт внутренние координаты. " +
            "Robot6Axes и FanucCobot6 требуют ровно 6 вращательных осей. Palletizing требует, чтобы первые 3 оси были вращательными. " +
            "Для команд панели укажите явные positions. Модель преобразует координаты, но не выбирает шаблон робота.")]
        string model = "Internal") =>
        JsonSerializer.Serialize(KinematicRobotLayout.Generate(name, setup, model), JsonSerializerOptions.Web);
}

internal static class KinematicRobotLayout
{
    internal static object Generate(string name, JsonElement setup, string model)
    {
        var fields = KinematicTree.Fields(setup, "setup", "base", "joints", "flange", "tcp", "assembly");
        var inputJoints = fields["joints"];
        // The root, mounting frame, flange and TCP share the tree's depth budget.
        if (inputJoints.ValueKind != JsonValueKind.Array || inputJoints.GetArrayLength() is < 1 or > 125)
            throw Error("setup.joints", "expected 1 to 125 joints");

        var nodes = new List<Dictionary<string, object?>> { new() { ["id"] = "Base", ["kind"] = "base" } };
        var mounting = Node("RobotBase", "fixed", "Base");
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
            var joint = KinematicTree.Fields(input, context, "point", "direction", "address", "kind",
                "min", "max", "unlimited", "home", "design", "control", "channel", "increment", "hasBrake", "scale",
                "parameterId", "priority", "order", "rapidFeed", "supportShortestPathRotation", "image", "drive");
            string kind = KinematicTree.ReadText(joint["kind"], context + ".kind", "rotary");
            if (kind is not ("rotary" or "linear")) throw Error(context + ".kind", "expected rotary or linear");
            var point = Point(joint["point"], context + ".point");
            var node = Node(id, kind, parent);
            if (joint["drive"].ValueKind == JsonValueKind.Undefined)
                node["address"] = FormattableString.Invariant($"A{jointIndex}");
            node["origin"] = Offset(point, parentPoint, context + ".point");
            Copy(node, joint, "point", "kind");
            nodes.Add(node);
            parent = id;
            parentPoint = point;
        }

        var flange = KinematicTree.Fields(fields["flange"], "setup.flange", "point", "rotation", "image");
        var flangeNode = Node("Flange", "fixed", parent);
        flangeNode["origin"] = Offset(Point(flange["point"], "setup.flange.point"), parentPoint, "setup.flange.point");
        Copy(flangeNode, flange, "point");
        nodes.Add(flangeNode);

        var tcpNode = Node("TCP", "tool", "Flange");
        tcpNode["number"] = 1;
        if (fields["tcp"].ValueKind != JsonValueKind.Undefined)
            Copy(tcpNode, KinematicTree.Fields(fields["tcp"], "setup.tcp", "origin", "rotation", "number", "channel", "applications"));
        nodes.Add(tcpNode);

        var definition = new Dictionary<string, object?> { ["name"] = name, ["group"] = "Robot", ["nodes"] = nodes };
        if (fields["assembly"].ValueKind != JsonValueKind.Undefined) definition["assembly"] = fields["assembly"];
        var draftDefinition = JsonSerializer.SerializeToElement(definition);
        var tree = KinematicTree.ForPreview(draftDefinition);
        var axes = tree.Nodes.Where(node => node.IsMotion).ToArray();
        if (model != "Internal" && axes.Any(axis => axis.Drive != null))
            throw Error("model", "explicit drives require Internal coordinates");
        var robotInput = PreviewInput(model, axes);
        return new
        {
            schema = "mm.robot-layout/1",
            baseNode = "RobotBase",
            joints = axes.Select(axis => new { axis.Id, axis.Address }),
            flangeNode = "Flange",
            tcpNode = "TCP",
            draftArguments = new { definition = draftDefinition },
            robotInput
        };
    }

    private static object PreviewInput(string model, KinematicNode[] axes)
    {
        if (model == "Internal") return new { model };
        int rotaryCount = model switch
        {
            "Robot6Axes" or "FanucCobot6" when axes.Length == 6 => 6,
            "Robot6Axes" or "FanucCobot6" => throw Error("model", $"{model} requires exactly six rotary joints"),
            "Palletizing" => 3,
            _ => throw Error("model", "expected Internal, Robot6Axes, FanucCobot6 or Palletizing")
        };
        if (axes.Length < rotaryCount || axes.Take(rotaryCount).Any(axis => axis.Kind != "rotary"))
            throw Error("model", $"{model} requires its first {rotaryCount} joints to be rotary");
        return new { model, addresses = axes.Take(rotaryCount).Select(axis => axis.Address).ToArray() };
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
