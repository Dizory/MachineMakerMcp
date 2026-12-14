using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    internal sealed record SpindleImage(string Axis, byte[] Bytes, string Sha256,
        double[] LocalMatrixRowMajor, string Status, int SnapCount);

    private sealed record SpindleImageInput(string Axis, string Path, string SourceSha256,
        string Frame, string Units, bool AllowEmptyAxis = false);

    internal static async Task<SpindleImage[]> ReadSpindleImages(JsonElement input, CancellationToken token)
    {
        const string invalid = "SWISS_SPINDLE_IMAGES_INVALID";
        const int limit = FileLimit < MillingInventory.ImageLimit ? FileLimit : MillingInventory.ImageLimit;
        token.ThrowIfCancellationRequested();
        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() != 2)
            throw new McpException(invalid);

        SpindleImageInput[] items;
        try { items = input.Deserialize<SpindleImageInput[]>(SwissTools.Input) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException(invalid); }
        if (items.Any(item => item is null || item.Axis is not ("C1" or "C2") ||
            item.Frame != "axis-local" || item.Units != "mm") || items[0].Axis == items[1].Axis)
            throw new McpException(invalid);

        if (items[0].Axis == "C2") (items[0], items[1]) = (items[1], items[0]);
        var images = new SpindleImage[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            var bytes = await Snapshot(item.Path, item.SourceSha256, token, limit: limit);
            var info = OsdExchange.Read(bytes, token, out _);
            if (!AssemblyTools.IsRigid(info.matrixRowMajor))
                throw new McpException("OSD_SOURCE_MATRIX");

            if (info.metadataOnly)
            {
                if (!item.AllowEmptyAxis) throw new McpException("OSD_PACKAGE_EMPTY_AXIS");
            }
            else
            {
                if (info.surfaceVertices == 0) throw new McpException("OSD_PACKAGE_NO_SURFACE");
                if (item.AllowEmptyAxis) throw new McpException("OSD_PACKAGE_EXPECTED_EMPTY_AXIS");
            }

            images[i] = new(item.Axis, bytes, info.sha256, info.matrixRowMajor,
                info.metadataOnly ? "EMPTY_AXIS" : "ok", info.snapCount);
        }

        token.ThrowIfCancellationRequested();
        return images;
    }
}
