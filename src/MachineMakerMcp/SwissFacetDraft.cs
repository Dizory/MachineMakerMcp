using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class SwissFacetDraft
{
    internal sealed record Job(byte[] Source, string SourceSha256, string ManifestSha256,
        JsonElement Setup, JsonElement AssemblyToX1, JsonElement Bindings);

    private const string ProfileError = "SWISS_DRAFT_PROFILE";
    private const string SourcePin = "006edad1a086443c8f3d8beaaafaa94179ff38bb3ccbf4635ecda5735ff142b5";
    private const string ManifestPin = "1daf384eaff8f59d50c911321c071ebcc410c8ac11bd1f9636f8665e00edb4aa";
    private const string X1Pin = "eb593b8ec54461a57a36383bbbc904cb568c3b16add7fa1ada1726dea375a5cf";
    private const string BPin = "7fe5ea45b786725936e80e4488c3144d33eea91638712c7b94ceb11b711572ae";

    internal static SwissWorker.Plan Prepare(Job job, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (job.Source is not { Length: 5778 } || job.SourceSha256 != SourcePin || Digest(job.Source) != SourcePin)
            throw new McpException(ProfileError);
        if (job.ManifestSha256 != ManifestPin)
            throw new McpException("STEP_MANIFEST_MISMATCH");

        var geometry = StepPart21.ReadFacets(job.Source, token);
        SwissTools.StepLocalPlan plan;
        SwissFacetImages facets;
        try
        {
            (plan, facets) = StepSession.BuildSwissFacetImages(geometry, job.SourceSha256, job.ManifestSha256,
                job.Setup, job.AssemblyToX1, job.Bindings, token);
        }
        catch (McpException e) when (e.Message != "STEP_MANIFEST_MISMATCH")
        {
            throw new McpException(ProfileError);
        }

        double initial = job.Setup.GetProperty("initialDeg").GetDouble();
        double design = job.Setup.GetProperty("designDeg").GetDouble();
        double thickness = job.Setup.GetProperty("thicknessMm").GetDouble();
        double[] center = job.Setup.GetProperty("centerInX1Mm").EnumerateArray().Select(value => value.GetDouble()).ToArray();
        double[] assembly = [0, -1, 0, 8.5, 1, 0, 0, -17.25, 0, 0, 1, 32.75, 0, 0, 0, 1];
        if (thickness != 10 || !center.AsSpan().SequenceEqual([12.5, -25.25, 37.75]) ||
            plan.Placements is not
            [
                { NodeId: "/Items/0", Branch: "fixed" } fixedPart,
                { NodeId: "/Items/1", Branch: "rotating" },
                { NodeId: "/Items/2", Branch: "rotating" }
            ] || !fixedPart.LocalMatrixRowMajor.AsSpan().SequenceEqual(assembly) ||
            facets.Contents.Count != 2 ||
            !facets.Contents.TryGetValue("AxisX1.osd", out var x1) || x1.Length != 448 || Digest(x1) != X1Pin ||
            !facets.Contents.TryGetValue("AxisB.osd", out var b) || b.Length != 656 || Digest(b) != BPin)
            throw new McpException(ProfileError);
        if (!SwissWorker.SupportedAngles(initial, design)) throw new McpException(SwissWorker.PrecisionError);

        return new(initial, design, center, thickness, plan.Placements,
            new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["AxisX1"] = x1, ["AxisB"] = b }, facets);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
