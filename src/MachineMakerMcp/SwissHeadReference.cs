using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    // Keep the preview independent of the assembly's own inventory, including when
    // another session generated it. Neither source paths nor a second OSD read are needed.
    private sealed record SwissHeadReference(JsonElement Setup, string AxisX1Sha256, string AxisBSha256)
    {
        internal static CheckedHead Read(JsonElement input)
        {
            const string error = "SWISS_HEAD_REFERENCE";
            try
            {
                var value = input.Deserialize<SwissHeadReference>(SwissTools.Input);
                if (value is null || !ValidImagePin(new("AxisX1", value.AxisX1Sha256)) ||
                    !ValidImagePin(new("AxisB", value.AxisBSha256)))
                    throw new McpException(error);
                var pose = SwissTools.CalculateManualB(value.Setup);
                var xml = new SwissOsdDraft.XmlParameters(value.Setup);
                if (xml.PrecisionErrors(pose.Holders).Any())
                    throw new McpException(error);
                return new(xml, pose.Holders, value.AxisX1Sha256, value.AxisBSha256);
            }
            catch (JsonException) { throw new McpException(error); }
        }
    }

    private sealed record CheckedHead(SwissOsdDraft.XmlParameters Setup, SwissTools.HolderPositions Holders,
        string AxisX1Sha256, string AxisBSha256);

    private static JsonNode CompareSwissHead(CheckedHead reference, ContactSetup actual,
        LinkTarget stationary, LinkTarget rotating)
    {
        // Compare the inputs to every static pose, even for a single requested angle.
        // OSD hashes cover the complete node-local matrices as well as both meshes.
        var differences = new List<string>();
        if (stationary.Status != "ok" || stationary.Sha256 != reference.AxisX1Sha256) differences.Add("AxisX1");
        if (rotating.Status != "ok" || rotating.Sha256 != reference.AxisBSha256) differences.Add("AxisB");
        var setup = reference.Setup;
        if (setup.Initial != actual.InitialDeg) differences.Add("initialDeg");
        if (setup.Design != actual.DesignDeg) differences.Add("designDeg");
        if (setup.Thickness != actual.ThicknessMm) differences.Add("thicknessMm");
        if (!setup.Center.SequenceEqual(actual.CenterInX1Mm)) differences.Add("centerInX1Mm");
        var expected = reference.Holders;
        if (actual.Holders is null || !expected.Lathe7.SequenceEqual(actual.Holders.Lathe7)) differences.Add("lathe7");
        if (actual.Holders is null || !expected.Axial11.SequenceEqual(actual.Holders.Axial11)) differences.Add("axial11");
        return JsonSerializer.SerializeToNode(new { matches = differences.Count == 0, differences })!;
    }
}
