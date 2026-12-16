using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class ChWorker
{
    internal const int OsdLimit = 16 * 1024 * 1024;
    internal const int ChLimit = 8 * 1024 * 1024;
    internal const string InputError = "CH_INPUT_INVALID";
    internal const string GenerationError = "CH_GENERATION_FAILED";

    internal sealed record Output(byte[] Data, ChStream.Summary Geometry, string Approximation, string? FallbackReason);

    internal static Output Generate(byte[] osd, int preset, CancellationToken token, int maxHulls = 1)
    {
        if (preset is not (1 or 2) || maxHulls is < 1 or > 64) throw new McpException(InputError);
        double[] matrix = SwissHulls.ValidateOsd(osd, token);
        var source = OsdMesh.Decode(osd, placed: false, token);
        int limit = preset == 1 ? 128 : 256;
        var parts = ChPartition.Build(source, limit, maxHulls, token);
        var hulls = parts.Select(local => new HullContact.Hull(local.Geometry.Vertices.Select(p =>
            new[] { Row(0, p), Row(4, p), Row(8, p) }).ToArray(), local.Geometry.Triangles)).ToArray();
        try
        {
            foreach (var hull in hulls) _ = HullContact.Prepare(hull, token);
            byte[] data = ChStandaloneStream.Write(hulls, matrix, preset, token);
            var geometry = SwissHulls.Verify(data, matrix, token, preset);
            string? fallback = parts.Select(p => p.FallbackReason).FirstOrDefault(r => r != null);
            string approximation = parts.Length > 1 ? "convexParts" :
                fallback is null or ChPartition.PartitionUnavailable ? "convexHull" : "orientedBoundingBox";
            return new(data, geometry, approximation, fallback);
        }
        catch (InvalidDataException) { throw new McpException(GenerationError); }

        double Row(int i, double[] p) => matrix[i] * p[0] + matrix[i + 1] * p[1] + matrix[i + 2] * p[2] + matrix[i + 3];
    }
}
