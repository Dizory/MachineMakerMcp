using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

public static partial class SwissTools
{
    private sealed record BasePoseRequest(string Frame, string Units, double[] X1ToBaseAtHome,
        double X1Mm, double Y1Mm, JsonElement ExpectedAxes);

    private static object HeadInBase(ManualB head, JsonElement input)
    {
        BasePoseRequest request;
        try { request = input.Deserialize<BasePoseRequest>(Input) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException("SWISS_BASE_FORMAT"); }
        if (request.Frame != "Base" || request.Units != "mm") throw new McpException("SWISS_BASE_FORMAT");
        if (!AssemblyTools.IsRigid(request.X1ToBaseAtHome)) throw new McpException("SWISS_BASE_MATRIX");

        var axes = SwissAxisComparison.ParseXmlExpectations(request.ExpectedAxes);
        var offset = axes.HeadOffsetInBase(request.X1Mm, request.Y1Mm);
        double[] x1ToBase = [.. request.X1ToBaseAtHome];
        for (int i = 0; i < 3; i++) x1ToBase[4 * i + 3] += offset[i];
        if (!x1ToBase.All(double.IsFinite)) throw new McpException("SWISS_BASE_RANGE");

        // The socket matrices already include their block and B transforms in X1.
        try
        {
            return new
            {
                request.Frame, request.Units, request.X1Mm, request.Y1Mm, offsetFromHomeMm = offset,
                x1ToBase, axisBToBase = ApplyRotation(x1ToBase, head.AxisB),
                lathe7ToBase = ApplyRotation(x1ToBase, head.Lathe7),
                axial11ToBase = ApplyRotation(x1ToBase, head.Axial11),
                camVerified = false, motionChecked = false, chChecked = false
            };
        }
        catch (McpException ex) when (ex.Message == "POSE_MATRIX")
        {
            throw new McpException("SWISS_BASE_RANGE");
        }
    }
}
