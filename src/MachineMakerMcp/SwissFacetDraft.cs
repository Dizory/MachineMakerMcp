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
    // Both reference poses belong to the same pinned fixture at the original pivot.
    private static readonly double[] ReferenceX1 = [0, -1, 0, 8.5, 1, 0, 0, -17.25, 0, 0, 1, 32.75, 0, 0, 0, 1];
    private static readonly double[] ReferenceB = [-0.0, -0.0, -1, 5, 1, 0, 0, 8, 0, -1, 0, -4, 0, 0, 0, 1];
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
        double[] assembly = job.AssemblyToX1.GetProperty("matrixRowMajor").EnumerateArray()
            .Select(value => value.GetDouble()).ToArray();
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
            !facets.Contents.TryGetValue("AxisB.osd", out var b) || !MatchesImages(fixedMask, x1, b, center, assembly))
            throw new McpException(ProfileError);
        if (!SwissWorker.SupportedAngles(initial, design)) throw new McpException(SwissWorker.PrecisionError);
        if (!SwissWorker.SupportedDimensions(center, thickness))
            throw new McpException(SwissWorker.DimensionPrecisionError);
        if (!SwissWorker.SupportedHolders(plan.Setup.Holders))
            throw new McpException(SwissWorker.HolderPrecisionError);

        return new(initial, design, center, thickness, plan.Placements,
            new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["AxisX1"] = x1, ["AxisB"] = b }, plan.Setup, facets);
    }

    internal static bool MatchesImages(int fixedMask, ReadOnlySpan<byte> x1, ReadOnlySpan<byte> image,
        ReadOnlySpan<double> center, double[]? assembly = null)
    {
        assembly ??= ReferenceX1;
        if (fixedMask is < 1 or > 6 || center.Length != 3 || !AssemblyTools.IsRigid(assembly)) return false;
        var pins = PinsByFixedMask[fixedMask - 1];
        // One four-triangle image and one eight-triangle image, in either order.
        if (x1.Length != pins.X1Length || image.Length != 448 + 656 - pins.X1Length) return false;
        // Derive the local B pose from the request, independently of the placement plan.
        // Neutral B maps centered X1 coordinates (X,Y,Z) to (-Z,Y,X).
        double[] local =
        [
            -assembly[8], -assembly[9], -assembly[10], center[2] - assembly[11],
             assembly[4],  assembly[5],  assembly[6],  assembly[7] - center[1],
             assembly[0],  assembly[1],  assembly[2],  assembly[3] - center[0],
             0, 0, 0, 1
        ];
        if (!AssemblyTools.IsRigid(local) || !MatchesImage(x1, assembly, ReferenceX1, pins.X1) ||
            !MatchesImage(image, local, ReferenceB, pins.B)) return false;

        // Both origins must remain resolvable at the native matrix readback tolerance.
        for (int i = 0; i < 3; i++)
        {
            double offset = assembly[4 * i + 3];
            double relative = i == 2 ? -local[3] : local[11 - 4 * i];
            if (Math.Abs(center[i] + relative - offset) > 1e-8 ||
                Math.Abs(offset - relative - center[i]) > 1e-8 ||
                Math.BitIncrement(Math.Abs(offset)) - Math.Abs(offset) > 1e-8)
                throw new McpException(SwissWorker.DimensionPrecisionError);
        }
        return true;
    }

    private static bool MatchesImage(ReadOnlySpan<byte> image, double[] expected, double[] baseline, string pin)
    {
        // For this exact STEP fixture the column-major matrix starts after the header and opcode.
        // Check every bit, including signed zeros, before substituting the reference pose in a copy.
        byte[] copy = image.ToArray();
        for (int i = 0; i < 16; i++)
        {
            int offset = 106 + (i % 4 * 4 + i / 4) * sizeof(double);
            if (BinaryPrimitives.ReadInt64LittleEndian(image[offset..]) != BitConverter.DoubleToInt64Bits(expected[i]))
                return false;
            BinaryPrimitives.WriteDoubleLittleEndian(copy.AsSpan(offset), baseline[i]);
        }
        return Digest(copy) == pin;
    }

    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
