using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

public static partial class SwissTools
{
    internal const string BasePoseDescription = "Необязательно, статическая поза в системе основания. " +
        "Укажите frame=Base, units=mm, x1ToBaseAtHome (жёсткая матрица 4×4 по строкам), " +
        "абсолютные x1Mm, y1Mm и expectedAxes с полными строками Base → Y1 → X1 из спецификации, " +
        "включая home, design, scale=1, inverted=false. " +
        "Матрицы X1, B и гнёзд №7 и №11 в Base вернутся отдельно в basePose.";

    private sealed record BasePoseRequest(string Frame, string Units, double[] X1ToBaseAtHome,
        double X1Mm, double Y1Mm, JsonElement ExpectedAxes);

    internal sealed record HeadBasePose(string Frame, string Units, double X1Mm, double Y1Mm,
        double[] OffsetFromHomeMm, double[] X1ToBase, double[] AxisBToBase, double[] Lathe7ToBase,
        double[] Axial11ToBase)
    {
        public bool CamVerified => false;
        public bool MotionChecked => false;
        public bool ChChecked => false;

        internal double[] PlaceImage(double[] osdToX1) => ComposeInBase(X1ToBase, osdToX1);

        internal HolderPoints PlacePoints(HolderPoints points)
        {
            try { return new(Frame, Units, TransformPoint(X1ToBase, points.Lathe7), TransformPoint(X1ToBase, points.Axial11)); }
            catch (McpException ex) when (ex.Message == "POSE_MATRIX") { throw new McpException("SWISS_BASE_RANGE"); }
        }
    }

    internal static HeadBasePose HeadInBase(ManualB head, JsonElement input)
    {
        BasePoseRequest request;
        try { request = input.Deserialize<BasePoseRequest>(Input) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException("SWISS_BASE_FORMAT"); }
        if (request.Frame != "Base" || request.Units != "mm") throw new McpException("SWISS_BASE_FORMAT");
        if (!AssemblyTools.IsRigid(request.X1ToBaseAtHome)) throw new McpException("SWISS_BASE_MATRIX");

        var axes = SwissAxisComparison.ParseXmlExpectations(request.ExpectedAxes);
        var offset = axes.HeadOffsetInBase(request.X1Mm, request.Y1Mm);
        // Keep existing range errors, but never accept a position rounded onto a valid boundary.
        if (!SwissAxisComparison.ExactScalar(input, "x1Mm", request.X1Mm) ||
            !SwissAxisComparison.ExactScalar(input, "y1Mm", request.Y1Mm))
            throw new McpException("SWISS_BASE_PRECISION");
        double[] x1ToBase = [.. request.X1ToBaseAtHome];
        for (int i = 0; i < 3; i++) x1ToBase[4 * i + 3] += offset[i];
        if (!x1ToBase.All(double.IsFinite)) throw new McpException("SWISS_BASE_RANGE");

        // The socket matrices already include their block and B transforms in X1.
        return new(request.Frame, request.Units, request.X1Mm, request.Y1Mm, offset, x1ToBase,
            ComposeInBase(x1ToBase, head.AxisB), ComposeInBase(x1ToBase, head.Lathe7),
            ComposeInBase(x1ToBase, head.Axial11));
    }

    private static double[] ComposeInBase(double[] x1ToBase, double[] pose)
    {
        try { return ApplyRotation(x1ToBase, pose); }
        catch (McpException ex) when (ex.Message == "POSE_MATRIX") { throw new McpException("SWISS_BASE_RANGE"); }
    }
}
