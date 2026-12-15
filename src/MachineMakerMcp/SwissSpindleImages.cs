using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    internal sealed record SpindleImage(string Axis, byte[] Bytes, string Sha256,
        double[] LocalMatrixRowMajor, string Status, int SnapCount)
    {
        internal string ParentId => Axis == "Base" ? "Schema" : SwissImageNodes.Stem(Axis);
    }

    private sealed record SpindleImageInput(string Axis, string Path, string SourceSha256,
        string Frame, string Units, bool AllowEmptyAxis = false);

    private sealed record SwissNodeImageInput(string Role, string Path, string SourceSha256,
        string Frame, string Units, bool AllowEmptyAxis = false);

    internal static async Task<SpindleImage[]> ReadSpindleImages(JsonElement input, CancellationToken token)
    {
        const string invalid = "SWISS_SPINDLE_IMAGES_INVALID";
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
            images[i] = await ReadLocalImage(item.Axis, item.Path, item.SourceSha256, item.AllowEmptyAxis, token);
        }

        token.ThrowIfCancellationRequested();
        return images;
    }

    internal static async Task<SpindleImage[]> ReadSwissNodeImages(JsonElement input, CancellationToken token)
    {
        const string invalid = "SWISS_NODE_IMAGES_INVALID";
        token.ThrowIfCancellationRequested();
        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() is < 1 or > 6)
            throw new McpException(invalid);

        SwissNodeImageInput[] items;
        try { items = input.Deserialize<SwissNodeImageInput[]>(SwissTools.Input) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException(invalid); }
        if (items.Any(item => item is null || item.Frame != "node-local" || item.Units != "mm"))
            throw new McpException(invalid);

        try { SwissImageNodes.Validate(items.Select(item => item.Role).ToArray()); }
        catch (InvalidDataException) { throw new McpException(invalid); }

        Array.Sort(items, (left, right) => StringComparer.Ordinal.Compare(left.Role, right.Role));
        var images = new SpindleImage[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            images[i] = await ReadLocalImage(item.Role, item.Path, item.SourceSha256, item.AllowEmptyAxis, token);
        }

        token.ThrowIfCancellationRequested();
        return images;
    }

    private static async Task<SpindleImage> ReadLocalImage(string axis, string path, string sourceSha256,
        bool allowEmptyAxis, CancellationToken token)
    {
        const int limit = FileLimit < MillingInventory.ImageLimit ? FileLimit : MillingInventory.ImageLimit;
        var bytes = await Snapshot(path, sourceSha256, token, limit: limit);
        var info = OsdExchange.Read(bytes, token, out _);
        if (!AssemblyTools.IsRigid(info.matrixRowMajor))
            throw new McpException("OSD_SOURCE_MATRIX");

        if (info.metadataOnly)
        {
            if (!allowEmptyAxis) throw new McpException("OSD_PACKAGE_EMPTY_AXIS");
        }
        else
        {
            if (info.surfaceVertices == 0) throw new McpException("OSD_PACKAGE_NO_SURFACE");
            if (allowEmptyAxis) throw new McpException("OSD_PACKAGE_EXPECTED_EMPTY_AXIS");
        }

        return new(axis, bytes, info.sha256, info.matrixRowMajor,
            info.metadataOnly ? "EMPTY_AXIS" : "ok", info.snapCount);
    }
}
