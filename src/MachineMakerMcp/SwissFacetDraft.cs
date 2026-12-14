using System.Buffers.Binary;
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
    // Bits 1, 2 and 4 identify the occurrences [68], [73] and [186] on X1.
    // The complement goes to B. Both images must match the same assignment in STEP order.
    private sealed record ImagePins(int X1Length, string X1, string B);
    private static readonly ImagePins[] PinsByFixedMask =
    [
        // Masks 1 through 6, with the original pivot for the B digest.
        new(448, "eb593b8ec54461a57a36383bbbc904cb568c3b16add7fa1ada1726dea375a5cf",
            "7fe5ea45b786725936e80e4488c3144d33eea91638712c7b94ceb11b711572ae"),
        new(448, "5161070adbedab99d6321d291badeac305f71c9a890ca344859d1837eeeed390",
            "c670783694747be54b8040be209f2319c93d1e29fea4c0fe8192460211bd7a60"),
        new(656, "df2df4517b0d91f33d02f8bf445df0345c1dceba2d40dd699752ae93e6e67721",
            "9f93552942720fe3c2c7829f50cda5a713666db1733a315f0cac3b54ee330268"),
        new(448, "1c9f5e284e1d310847d88cdde34502a3aeac96679a644e0bb3c4783c30c1f2bb",
            "b8686d58683e3e7f5530dbd2de106d9213dd6b522bc4cd25f45802a0bfca274c"),
        new(656, "948307fd19083d7ae0965d728c1f36e371f8cd5a011c1b90a4046f15fca9bcac",
            "5070f00fafaf0790246f90961f8e4e0bab128d00acdd5483f713d83db01db2d7"),
        new(656, "879efcd0ac856a9422caf3e9a85bc626c027e52385c33745a821776e4c4fb248",
            "5a6eef29d869a0cee6af584230870f3ce9dee6b5ce9a160e8ea74a8ae8c0bce4"),
    ];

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
        if (plan.Placements.Length != 3) throw new McpException(ProfileError);
        int fixedMask = 0;
        for (int i = 0; i < plan.Placements.Length; i++)
        {
            var part = plan.Placements[i];
            if (part.NodeId != $"/Items/{i}") throw new McpException(ProfileError);
            if (part is { Branch: "fixed", ParentId: "AxisX1" } &&
                part.LocalMatrixRowMajor.AsSpan().SequenceEqual(assembly))
                fixedMask |= 1 << i;
            else if (part is not { Branch: "rotating", ParentId: "AxisB" })
                throw new McpException(ProfileError);
        }
        if (facets.Contents.Count != 2 ||
            !facets.Contents.TryGetValue("AxisX1.osd", out var x1) ||
            !facets.Contents.TryGetValue("AxisB.osd", out var b) || !MatchesImages(fixedMask, x1, b, center))
            throw new McpException(ProfileError);
        if (!SwissWorker.SupportedAngles(initial, design)) throw new McpException(SwissWorker.PrecisionError);
        if (!SwissWorker.SupportedDimensions(center, thickness))
            throw new McpException(SwissWorker.DimensionPrecisionError);

        return new(initial, design, center, thickness, plan.Placements,
            new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["AxisX1"] = x1, ["AxisB"] = b }, facets);
    }

    internal static bool MatchesImages(int fixedMask, ReadOnlySpan<byte> x1, ReadOnlySpan<byte> image,
        ReadOnlySpan<double> center)
    {
        if (fixedMask is < 1 or > 6 || center.Length != 3) return false;
        var pins = PinsByFixedMask[fixedMask - 1];
        // One four-triangle image and one eight-triangle image, in either order.
        if (x1.Length != pins.X1Length || image.Length != 448 + 656 - pins.X1Length ||
            Digest(x1) != pins.X1) return false;
        // The inverse neutral B maps (X,Y,Z) to (-Z,Y,X) after subtracting the center.
        // Only the translation column of this pinned OSD may vary. Check the signs of zeros too.
        const int offset = 106 + 12 * sizeof(double);
        double x = center[2] - 32.75, y = -17.25 - center[1], z = 8.5 - center[0];
        Span<byte> expected = stackalloc byte[24];
        BinaryPrimitives.WriteDoubleLittleEndian(expected, x);
        BinaryPrimitives.WriteDoubleLittleEndian(expected[8..], y);
        BinaryPrimitives.WriteDoubleLittleEndian(expected[16..], z);
        if (!image.Slice(offset, expected.Length).SequenceEqual(expected)) return false;

        // Use the original reference translation for the digest only. Never change the output.
        byte[] reference = image.ToArray();
        BinaryPrimitives.WriteDoubleLittleEndian(reference.AsSpan(offset), 5);
        BinaryPrimitives.WriteDoubleLittleEndian(reference.AsSpan(offset + 8), 8);
        BinaryPrimitives.WriteDoubleLittleEndian(reference.AsSpan(offset + 16), -4);
        if (Digest(reference) != pins.B) return false;

        // A very remote pivot can erase the assembly offset even if XML preserves the pivot.
        if (!(Math.Abs(center[0] + z - 8.5) <= 1e-8 && Math.Abs(center[1] + y + 17.25) <= 1e-8 &&
              Math.Abs(center[2] - x - 32.75) <= 1e-8))
            throw new McpException(SwissWorker.DimensionPrecisionError);
        return true;
    }

    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
