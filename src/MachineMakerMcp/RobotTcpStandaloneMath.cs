namespace MachineMakerMcp;

internal static partial class KinematicTcp
{
    private static readonly double[][] NativeAxes = [[1, 0, 0], [0, 1, 0], [0, 0, 1]];

    internal static (double[] Frame, double[] Visual) ComposeNative(RobotTcpWorker.NativeProfile profile,
        RobotTcpWorker.PoseRules rules, double[] position, double[] rotation, double length, string orientation)
    {
        double[] frame = profile.Mode switch
        {
            RobotTcpWorker.NativeRotation.Quaternion => Quaternion(rotation),
            RobotTcpWorker.NativeRotation.RotationVector or RobotTcpWorker.NativeRotation.NegativeRotationVector =>
                RotationVectorRadians(rotation, profile.Format, profile.Mode),
            _ => NativeOrderedRotation(rules.Turns, rotation)
        };

        var additional = FixedXyz(rules.AdditionalRotation);
        double[] lengthVector;
        if (rules.TemplateLengthAxis != 0)
        {
            double[] orientationAngles = orientation switch
            {
                "XPositive" => [0, 90, 0],
                "XNegative" => [0, -90, 0],
                "YPositive" => [-90, 0, 0],
                "YNegative" => [90, 0, 0],
                "ZNegative" => [0, 0, 0],
                _ => [0, -180, 0]
            };
            var inverseOrientation = Transpose(FixedXyz(orientationAngles));
            var lengthRotation = rules.OrientationFirst
                ? KinematicPoses.Multiply(inverseOrientation, additional)
                : KinematicPoses.Multiply(additional, inverseOrientation);
            lengthVector = RotatedLength(lengthRotation, rules.TemplateLengthAxis, length);
        }
        else
        {
            int axis = orientation == "Default" ? rules.DefaultLengthAxis : rules.TurnedLengthAxis;
            lengthVector = new double[3];
            lengthVector[Math.Abs(axis) - 1] = Math.Sign(axis) * length;
        }

        for (int i = 0; i < 3; i++)
        {
            int row = i * 4;
            double offset = rules.LengthBeforeRotation ? lengthVector[i] :
                frame[row] * lengthVector[0] + frame[row + 1] * lengthVector[1] + frame[row + 2] * lengthVector[2];
            frame[row + 3] = NativeComponent(position, rules.Position[i]) + offset;
        }

        return (frame, NativeVisual(rules, frame, additional));
    }

    internal static (double[] Frame, double[] Visual) ComposeMeasuredNative(RobotTcpWorker.PoseRules rules, System.Text.Json.JsonElement measured)
    {
        var frame = Vector(measured, "measuredFrame", 16);
        if (!AssemblyTools.IsRigid(frame)) throw Error("measuredFrame must be a proper rigid transformation");
        return (frame, NativeVisual(rules, frame, FixedXyz(rules.AdditionalRotation)));
    }

    private static double[] NativeVisual(RobotTcpWorker.PoseRules rules, double[] frame, double[] additional)
    {
        var visual = rules.ApplyAdditionalToVisual ? KinematicPoses.Multiply(frame, additional) : frame;
        if (rules.Pivot is { } pivot) visual = KinematicPoses.Multiply(FixedXyz(pivot), visual);
        return visual;
    }

    private static double[] NativeOrderedRotation((int Axis, int Field)[] turns, double[] values)
    {
        double[] matrix = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        foreach (var (axis, field) in turns)
            matrix = KinematicPoses.Multiply(matrix, Turn(NativeAxes[axis - 1], NativeComponent(values, field)));
        return matrix;
    }

    private static double[] RotationVectorRadians(double[] values, string format, RobotTcpWorker.NativeRotation mode)
    {
        double scale = format == "AxisAngleDeg" ? Math.PI / 180 : 1;
        if (mode == RobotTcpWorker.NativeRotation.NegativeRotationVector) scale = -scale;
        return RotationVector([values[0] * scale, values[1] * scale, values[2] * scale]);
    }

    private static double NativeComponent(double[] values, int signedField) =>
        Math.Sign(signedField) * values[Math.Abs(signedField) - 1];

    private static double[] RotatedLength(double[] rotation, int axis, double length)
    {
        int column = Math.Abs(axis) - 1;
        double signedLength = Math.Sign(axis) * length;
        return [rotation[column] * signedLength, rotation[column + 4] * signedLength, rotation[column + 8] * signedLength];
    }
}
