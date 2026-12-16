using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "calibrate_robot_base", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Вычислить правую систему базы робота по трём опорным точкам в общей системе станка. " +
         "Возвращает base для generate_robot_layout и create_robot_spec в режиме explicitTree.")]
    public static string CalibrateRobotBase(
        [Description("Точки в мм {origin:[x,y,z],xPoint:[x,y,z],xyPoint:[x,y,z]}. " +
            "xPoint задаёт сторону +X, xyPoint лежит в плоскости XY со стороны +Y.")]
        JsonElement referencePoints) => JsonSerializer.Serialize(KinematicRobotBaseCalibration.Calculate(referencePoints),
            JsonSerializerOptions.Web);
}

internal static partial class KinematicRobotBaseCalibration
{
    internal sealed record Frame(double[] Origin, double[] Rotation);
    internal sealed record Result(string Schema, Frame Base, double[] WorldMatrix, double ReferenceAngleDegrees);

    internal static Result Calculate(JsonElement referencePoints)
    {
        var points = KinematicTree.Fields(referencePoints, "referencePoints", "origin", "xPoint", "xyPoint");
        var origin = Point(points["origin"], "origin");
        var x = Direction(Point(points["xPoint"], "xPoint"), origin);
        var inPlane = Direction(Point(points["xyPoint"], "xyPoint"), origin);
        var normal = Cross(x, inPlane);
        double sine = Length(normal);
        if (sine <= 1e-8) throw Error("the reference points are collinear or too close to collinear");
        var z = Scale(normal, 1 / sine);
        var y = Cross(z, x);
        double[] world =
        [
            x[0], y[0], z[0], origin[0],
            x[1], y[1], z[1], origin[1],
            x[2], y[2], z[2], origin[2],
            0, 0, 0, 1
        ];
        var rotation = FixedXyzAngles(world);
        double dot = x[0] * inPlane[0] + x[1] * inPlane[1] + x[2] * inPlane[2];
        return new("mm.robot-base-calibration/1", new(origin, rotation), world, Math.Atan2(sine, dot) * DegreesPerRadian);
    }

    private const double DegreesPerRadian = 180 / Math.PI;

    internal static double[] FixedXyzAngles(double[] world)
    {
        double cosY = double.Hypot(world[0], world[4]);
        return
        [
            Math.Atan2(cosY > 1e-12 ? world[9] : -world[6], cosY > 1e-12 ? world[10] : world[5]) * DegreesPerRadian,
            Math.Atan2(-world[8], cosY) * DegreesPerRadian,
            cosY > 1e-12 ? Math.Atan2(world[4], world[0]) * DegreesPerRadian : 0
        ];
    }

    private static double[] Point(JsonElement input, string key)
    {
        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() != 3)
            throw Error(key + " requires three coordinates");
        return input.EnumerateArray().Select(value =>
            value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double n) && float.IsFinite((float)n)
                ? n : throw Error(key + " requires finite coordinates in the XML range")).ToArray();
    }

    private static double[] Direction(double[] point, double[] origin)
    {
        double[] offset = [point[0] - origin[0], point[1] - origin[1], point[2] - origin[2]];
        double largest = offset.Max(Math.Abs);
        if (largest == 0) throw Error("reference points must differ from the origin");
        double[] scaled = [offset[0] / largest, offset[1] / largest, offset[2] / largest];
        return Scale(scaled, 1 / Length(scaled));
    }

    private static double Length(double[] value) => double.Hypot(double.Hypot(value[0], value[1]), value[2]);

    private static double[] Scale(double[] value, double factor) =>
        [value[0] * factor, value[1] * factor, value[2] * factor];

    private static double[] Cross(double[] a, double[] b) =>
        [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];

    private static McpException Error(string reason) => new("ROBOT_BASE_CALIBRATION: " + reason);
}
