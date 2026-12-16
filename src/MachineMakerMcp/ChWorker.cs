using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class ChWorker
{
    internal const int OsdLimit = 16 * 1024 * 1024;
    internal const int ChLimit = 8 * 1024 * 1024;
    internal const string InputError = "CH_INPUT_INVALID";
    internal const string GenerationError = "CH_GENERATION_FAILED";

    internal sealed record Output(byte[] Data, ChStream.Summary Geometry, string Approximation, string? FallbackReason);

    internal static Output Generate(byte[] osd, int preset, CancellationToken token)
    {
        if (preset is not (1 or 2)) throw new McpException(InputError);
        double[] matrix = SwissHulls.ValidateOsd(osd, token);
        var source = OsdMesh.Decode(osd, placed: false, token);
        var local = ChStandaloneHull.Build(source.Vertices, preset == 1 ? 128 : 256, token);
        var hull = new HullContact.Hull(local.Geometry.Vertices.Select(p =>
            new[] { Row(0, p), Row(4, p), Row(8, p) }).ToArray(), local.Geometry.Triangles);
        try
        {
            _ = HullContact.Prepare(hull, token);
            byte[] data = ChStandaloneStream.Write(hull, matrix, preset, token);
            var geometry = SwissHulls.Verify(data, matrix, token, preset);
            return new(data, geometry, local.FallbackReason == null ? "convexHull" : "orientedBoundingBox", local.FallbackReason);
        }
        catch (InvalidDataException) { throw new McpException(GenerationError); }

        double Row(int i, double[] p) => matrix[i] * p[0] + matrix[i + 1] * p[1] + matrix[i + 2] * p[2] + matrix[i + 3];
    }
}
