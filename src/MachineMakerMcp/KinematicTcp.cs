using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "calculate_robot_tcp", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Рассчитать TCP по полям панели MachineMaker 19 и данным конкретного шаблона робота. " +
        "Без аргументов возвращает каталог. Результат содержит локальную матрицу и правки definition.edits.")]
    public static string CalculateRobotTcp(
        [Description("Точный ID штатного шаблона из каталога.")] string? template = null,
        [Description("Объект {position,rotation,toolLength,toolOrientation?,ownerInConnector?} или " +
            "{calibration:{calibrationType,dx,dy,dz,r11,r12,r13,r21,r22,r23,r31,r32,r33},toolOrientation?,ownerInConnector?}. " +
            "Калибровка TCP обнуляет длину. Позиция и длина в мм. ownerInConnector — матрица родителя 4×4 по строкам.")] JsonElement? tcp = null,
        [Description("ID либо путь Schema/… к узлу TCP в явном дереве, чей родитель совпадает с системой ввода.")] string? nodeId = null) =>
        JsonSerializer.Serialize(KinematicTcp.Calculate(template, tcp, nodeId), JsonSerializerOptions.Web);
}

internal static partial class KinematicTcp
{
    private sealed record Profile(string Template, string Brand, string[] RotationFields, string RotationUnits,
        string[] SchemeFields, double[] AdditionalRotation, bool HasPivot = false);

    // These profiles use the named MM19 ToolBlock declarations and BrandMapping
    // rules. A manufacturer's other machine templates can define different rows.
    private static readonly Profile[] Profiles =
    [
        new("AbbRobotTemplate", "Abb", ["RX", "RY", "RZ", "RW"], "quaternion",
            ["q2", "q3", "q4", "q1"], [180, 0, -90], HasPivot: true),
        new("KukaRobotTemplate", "Kuka", ["A", "B", "C"], "deg",
            ["A", "B", "C"], [180, 0, -90]),
        new("FanucRobotTemplate", "Fanuc", ["W", "P", "R"], "deg",
            ["W", "P", "R"], [180, 0, 90]),
        new("UniversalRobotTemplate", "Universal", ["Rx", "Ry", "Rz"], "rad",
            ["RX", "RY", "RZ"], [180, 0, -90], HasPivot: true)
    ];

    private static readonly string[] Orientations = ["Default", "XPositive", "XNegative", "YPositive", "YNegative", "ZNegative"];
    private static readonly string[] CalibrationMatrixKeys = ["r11", "r12", "r13", "r21", "r22", "r23", "r31", "r32", "r33"];
    private const string ToolData = "MachineDimensions/ToolData/";
    private const double Degrees = 180 / Math.PI;
    private const double CalibrationSingularity = 1e-6;

    internal static object Calculate(string? template, JsonElement? tcp, string? nodeId)
    {
        const string schema = "mm.robot-tcp/1";
        if (template == null)
        {
            if (tcp.HasValue || nodeId != null) throw Error("select a template before supplying TCP data");
            return new
            {
                schema, units = "mm", toolOrientations = Orientations,
                templates = Profiles.Select(profile => new { profile.Template, profile.Brand, profile.RotationFields, profile.RotationUnits }),
                description = "Укажите координаты и поворот из панели TCP в порядке rotationFields либо передайте результат калибровки TCP."
            };
        }

        var profile = Profiles.SingleOrDefault(item => item.Template == template) ?? throw Error("unsupported template " + template);
        var fields = KinematicTree.Fields(tcp ?? default, "tcp", "position", "rotation", "toolLength",
            "toolOrientation", "ownerInConnector", "calibration");
        bool calibrationImported = fields["calibration"].ValueKind != JsonValueKind.Undefined;
        if (calibrationImported && (fields["position"].ValueKind != JsonValueKind.Undefined ||
            fields["rotation"].ValueKind != JsonValueKind.Undefined))
            throw Error("calibration replaces manual position and rotation");
        var (position, angles) = calibrationImported ? ReadCalibration(profile, fields["calibration"]) :
            (Vector(fields["position"], "position", 3), Vector(fields["rotation"], "rotation", profile.RotationFields.Length));
        double toolLength = calibrationImported ? 0 : KinematicSettings.Number(fields["toolLength"], "tcp.toolLength");
        string orientation = KinematicTree.ReadText(fields["toolOrientation"], "tcp.toolOrientation", "Default");
        double[] orientationAngles = orientation switch
        {
            "Default" => [0, -180, 0],
            "XPositive" => [0, 90, 0],
            "XNegative" => [0, -90, 0],
            "YPositive" => [-90, 0, 0],
            "YNegative" => [90, 0, 0],
            "ZNegative" => [0, 0, 0],
            _ => throw Error("unsupported tool orientation " + orientation)
        };
        double[] additional = FixedXyz(profile.AdditionalRotation);
        double[] inverseOrientation = Transpose(FixedXyz(orientationAngles));
        double[] tcpInOwner;
        double[] mapped;
        double[] toolVector;
        switch (profile.Brand)
        {
            case "Kuka":
                tcpInOwner = OrderedRotation(-angles[0], -angles[1], -angles[2]);
                mapped = [-position[1], -position[0], -position[2]];
                toolVector = Direction(KinematicPoses.Multiply(additional, inverseOrientation), toolLength);
                break;
            case "Fanuc":
                tcpInOwner = OrderedRotation(-angles[2], angles[1], angles[0]);
                mapped = [position[1], position[0], -position[2]];
                toolVector = Direction(KinematicPoses.Multiply(additional, inverseOrientation), toolLength);
                break;
            case "Abb":
                tcpInOwner = Quaternion(angles);
                mapped = position;
                toolVector = orientation == "Default" ? [0, 0, -toolLength] : [-toolLength, 0, 0];
                break;
            default:
                // The Universal direct profile negates its vector before passing
                // it to MM19's legacy negative-angle Rodrigues conversion.
                tcpInOwner = RotationVector(angles);
                mapped = position;
                toolVector = Direction(KinematicPoses.Multiply(inverseOrientation, additional), -toolLength);
                break;
        }
        for (int i = 0; i < 3; i++)
            tcpInOwner[4 * i + 3] = mapped[i] + tcpInOwner[4 * i] * toolVector[0] +
                tcpInOwner[4 * i + 1] * toolVector[1] + tcpInOwner[4 * i + 2] * toolVector[2];

        var owner = fields["ownerInConnector"].ValueKind == JsonValueKind.Undefined ? FixedXyz([0, 0, 0]) :
            Vector(fields["ownerInConnector"], "ownerInConnector", 16);
        if (!AssemblyTools.IsRigid(owner)) throw Error("ownerInConnector must be rigid");
        // The visual frame adds the brand's pivot before the typed pose and its
        // additional rotation after the pose, as in ComposeTcpVisualInConnector.
        var visual = profile.HasPivot ? KinematicPoses.Multiply(additional, tcpInOwner) :
            KinematicPoses.Multiply(tcpInOwner, additional);
        var tcpVisualInConnector = KinematicPoses.Multiply(owner, visual);
        var origin = new[] { tcpInOwner[3], tcpInOwner[7], tcpInOwner[11] };
        if (origin.Any(value => !float.IsFinite((float)value)) ||
            tcpVisualInConnector.Any(value => !float.IsFinite((float)value)))
            throw Error("TCP position exceeds the MachineCore range");
        var templateEdits = orientation == "Default" ?
            new[] { "X", "Y", "Z", "ToolLength" }.Concat(profile.SchemeFields)
                .Zip(position.Append(toolLength).Concat(angles),
                    (field, value) => new { op = "value", path = ToolData + field, value }).ToArray() : null;
        var frameEdit = FrameEdit(nodeId, tcpInOwner);
        bool universalCalibration = calibrationImported && profile.Brand == "Universal";
        var calibrationConversion = calibrationImported ? new
        {
            extractedRotation = new { components = angles, units = universalCalibration ? "deg" : profile.RotationUnits },
            panelRotation = new { fields = profile.RotationFields, components = angles, units = profile.RotationUnits },
            physicalVerified = false
        } : null;
        string[] notes =
        [
            "templateEdits меняет только существующие числовые поля ToolData штатного шаблона. Сверьте пути через inspect_kinematic_template.",
            "frameEdit задаёт вычисленную позу относительно родителя узла в явном дереве. Поворот и длина уже учтены.",
            "tcpVisualInConnector дополнительно учитывает правила размещения модели для марки робота.",
            .. (universalCalibration ? new[]
            {
                "При импорте Universal MM19 передаёт численные значения углов Эйлера в поля радианного вектора без пересчёта."
            } : Array.Empty<string>())
        ];
        return new
        {
            schema, template, profile.Brand, toolOrientation = orientation, toolLengthMm = toolLength,
            calibrationImported, calibrationConversion,
            matrixLayout = "rowMajor", vectorConvention = "column", tcpInOwner, tcpVisualInConnector, templateEdits, frameEdit,
            notes
        };
    }

    private static (double[] Position, double[] Angles) ReadCalibration(Profile profile, JsonElement calibration)
    {
        const string path = "tcp.calibration";
        var fields = KinematicTree.Fields(calibration, path,
            ["calibrationType", "id", "connectionId", "createdAtTimestamp", "updatedAtTimestamp",
             "dx", "dy", "dz", "x", "y", "z", "X", "Y", "Z", .. CalibrationMatrixKeys,
             .. CalibrationMatrixKeys.Select(key => key.ToUpperInvariant())]);
        var type = fields["calibrationType"];
        string? kind = type.ValueKind switch
        {
            JsonValueKind.String => type.GetString(),
            JsonValueKind.Number when type.TryGetInt32(out int code) => code == 0 ? "TCP" : code == 1 ? "FRAME" : null,
            _ => null
        };
        if (kind == "FRAME") throw Error("FRAME calibration is not a TCP result");
        if (kind != "TCP") throw Error("expected calibrationType TCP or 0");

        double Read(params string[] names)
        {
            var supplied = names.Where(name => fields[name].ValueKind != JsonValueKind.Undefined).ToArray();
            if (supplied is not [var name]) throw Error(path + "." + names[0] + " requires exactly one value");
            return KinematicSettings.Number(fields[name], path + "." + name);
        }

        double[] position = [Read("dx", "x", "X"), Read("dy", "y", "Y"), Read("dz", "z", "Z")];
        var matrix = new double[16];
        matrix[15] = 1;
        for (int i = 0; i < CalibrationMatrixKeys.Length; i++)
        {
            string key = CalibrationMatrixKeys[i];
            matrix[i + i / 3] = Read(key, key.ToUpperInvariant());
        }
        if (!AssemblyTools.IsRigid(matrix, 1e-6)) throw Error(path + " requires a proper rotation matrix");
        if (profile.Brand == "Abb") return (position, QuaternionComponents(matrix));

        // TcpTransforms reads the non-quaternion calibration rows as columns.
        var transposed = Transpose(matrix);
        if (profile.Brand == "Universal") return (position, CalibrationXyz(transposed));
        // Intrinsic ZYX and extrinsic XYZ share the same decomposition. MM19
        // presents the components in ABC and WPR field order, respectively.
        var zyx = CalibrationZyx(transposed);
        return (position, profile.Brand == "Kuka" ? zyx : [zyx[2], zyx[1], zyx[0]]);
    }

    private static double[] CalibrationZyx(double[] matrix)
    {
        double hypot = double.Hypot(matrix[9], matrix[10]);
        double middle = Math.Atan2(-matrix[8], hypot) * Degrees;
        if (hypot >= CalibrationSingularity)
            return [Math.Atan2(matrix[4], matrix[0]) * Degrees, middle, Math.Atan2(matrix[9], matrix[10]) * Degrees];
        var unmixed = KinematicPoses.Multiply(matrix, Turn([0, 1, 0], -middle));
        return [Math.Atan2(unmixed[4], unmixed[0]) * Degrees, middle, 0];
    }

    private static double[] CalibrationXyz(double[] matrix)
    {
        double hypot = double.Hypot(matrix[0], matrix[1]);
        double middle = Math.Atan2(matrix[2], hypot) * Degrees;
        if (hypot >= CalibrationSingularity)
            return [Math.Atan2(-matrix[6], matrix[10]) * Degrees, middle, Math.Atan2(-matrix[1], matrix[0]) * Degrees];
        var unmixed = KinematicPoses.Multiply(matrix, Turn([0, 1, 0], -middle));
        return [Math.Atan2(unmixed[9], unmixed[5]) * Degrees, middle, 0];
    }

    private static double[] QuaternionComponents(double[] matrix)
    {
        double trace = matrix[0] + matrix[5] + matrix[10];
        if (trace > 0)
        {
            double root = 2 * Math.Sqrt(1 + trace);
            return [(matrix[9] - matrix[6]) / root, (matrix[2] - matrix[8]) / root,
                (matrix[4] - matrix[1]) / root, root / 4];
        }
        // Match MM19's dominant diagonal and its tie order for half turns.
        int axis = matrix[0] > matrix[5] && matrix[0] > matrix[10] ? 0 : matrix[5] > matrix[10] ? 1 : 2;
        int second = (axis + 1) % 3, third = (axis + 2) % 3;
        double scale = 2 * Math.Sqrt(1 + matrix[5 * axis] - matrix[5 * second] - matrix[5 * third]);
        var components = new double[4];
        components[axis] = scale / 4;
        components[second] = (matrix[4 * axis + second] + matrix[4 * second + axis]) / scale;
        components[third] = (matrix[4 * axis + third] + matrix[4 * third + axis]) / scale;
        components[3] = (matrix[4 * third + second] - matrix[4 * second + third]) / scale;
        return components;
    }

    private static double[] Vector(JsonElement value, string key, int length)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != length)
            throw Error("tcp." + key + " requires " + length + " numeric components");
        return value.EnumerateArray().Select(component => KinematicSettings.Number(component, "tcp." + key)).ToArray();
    }

    private static double[] OrderedRotation(double z, double x, double y) => KinematicPoses.Multiply(
        KinematicPoses.Multiply(Turn([0, 0, 1], z), Turn([1, 0, 0], x)), Turn([0, 1, 0], y));

    private static double[] Turn(double[] axis, double angle) => KinematicPoses.JointMatrix(
        new("", null, "rotary", [0, 0, 0], axis, null, 0, 0, 0, 0, "CNC", 0, 0, null), angle, false);

    private static double[] FixedXyz(double[] angles) => KinematicPoses.Orientation(
        new("", null, "fixed", [0, 0, 0], [0, 0, 1], null, 0, 0, 0, 0, "CNC", 0, 0, null) { Rotation = angles });

    private static double[] Direction(double[] matrix, double length) =>
        [matrix[2] * length, matrix[6] * length, matrix[10] * length];

    private static double[] Transpose(double[] matrix) =>
        [matrix[0], matrix[4], matrix[8], 0, matrix[1], matrix[5], matrix[9], 0, matrix[2], matrix[6], matrix[10], 0, 0, 0, 0, 1];

    private static double[] RotationVector(double[] radians)
    {
        double norm = double.Hypot(double.Hypot(radians[0], radians[1]), radians[2]);
        if (norm == 0) return FixedXyz([0, 0, 0]);
        var (sin, cos) = Math.SinCos(norm / 2);
        return Quaternion([radians[0] / norm * sin, radians[1] / norm * sin, radians[2] / norm * sin, cos]);
    }

    private static double[] Quaternion(double[] components)
    {
        double norm = double.Hypot(double.Hypot(components[0], components[1]), double.Hypot(components[2], components[3]));
        if (norm == 0) throw Error("quaternion must have nonzero length");
        double x = components[0] / norm, y = components[1] / norm, z = components[2] / norm, w = components[3] / norm;
        return
        [
            1 - 2 * (y*y + z*z), 2 * (x*y - z*w), 2 * (x*z + y*w), 0,
            2 * (x*y + z*w), 1 - 2 * (x*x + z*z), 2 * (y*z - x*w), 0,
            2 * (x*z - y*w), 2 * (y*z + x*w), 1 - 2 * (x*x + y*y), 0,
            0, 0, 0, 1
        ];
    }

    private static double[] Euler(double[] matrix)
    {
        double cosY = double.Hypot(matrix[0], matrix[4]);
        return
        [
            (cosY > 1e-12 ? Math.Atan2(matrix[9], matrix[10]) : Math.Atan2(-matrix[6], matrix[5])) * Degrees,
            Math.Atan2(-matrix[8], cosY) * Degrees,
            (cosY > 1e-12 ? Math.Atan2(matrix[4], matrix[0]) : 0) * Degrees
        ];
    }

    internal static object? FrameEdit(string? id, double[] matrix) => id == null ? null : new
    {
        op = "frame", id = FrameId(id), origin = new[] { matrix[3], matrix[7], matrix[11] }, rotation = Euler(matrix)
    };

    internal static string FrameId(string id)
    {
        var segments = id.Split('/');
        if (segments.Length > 1 && segments[0] != "Schema") throw Error("node path must start with Schema/");
        foreach (string segment in segments.Skip(segments.Length > 1 ? 1 : 0))
            KinematicTree.CheckId(segment, "TCP node");
        return id;
    }

    private static McpException Error(string reason) => new("KINEMATIC_TCP: " + reason);
}
