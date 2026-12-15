using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissFacetDraftTests
{
    private const int SourceLength = 5778;
    private const int MatrixOffset = 106;
    private const string SourceSha256 = "006edad1a086443c8f3d8beaaafaa94179ff38bb3ccbf4635ecda5735ff142b5";
    private const string ManifestSha256 = "1daf384eaff8f59d50c911321c071ebcc410c8ac11bd1f9636f8665e00edb4aa";

    [Fact]
    public async Task PublicToolHonorsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StepTools.CreateSwissFacetDraft("unused.step", SourceSha256, ManifestSha256,
                default, default, default, cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublicToolRejectsInvalidDigestFormat(bool invalidSource)
    {
        string source = invalidSource ? SourceSha256.ToUpperInvariant() : SourceSha256;
        string manifest = invalidSource ? ManifestSha256 : ManifestSha256[..^1];

        var error = await Assert.ThrowsAsync<McpException>(() =>
            StepTools.CreateSwissFacetDraft("unused.step", source, manifest, default, default, default));

        Assert.Equal("STEP_DIGEST_FORMAT", error.Message);
    }

    [Fact]
    public void PrepareHonorsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var error = Assert.ThrowsAny<OperationCanceledException>(() =>
            SwissFacetDraft.Prepare(CreateJob(new byte[SourceLength], SourceSha256), cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(SourceLength)]
    [InlineData(SourceLength - 1)]
    public void PrepareRejectsBytesClaimingThePinnedProfile(int length)
    {
        var error = Assert.Throws<McpException>(() =>
            SwissFacetDraft.Prepare(CreateJob(new byte[length], SourceSha256), default));

        Assert.Equal("SWISS_DRAFT_PROFILE", error.Message);
    }

    [Fact]
    public void PrepareRejectsReplacementWithItsOwnCorrectDigest()
    {
        byte[] source = new byte[SourceLength];
        string digest = Convert.ToHexStringLower(SHA256.HashData(source));

        var error = Assert.Throws<McpException>(() =>
            SwissFacetDraft.Prepare(CreateJob(source, digest), default));

        Assert.Equal("SWISS_DRAFT_PROFILE", error.Message);
    }

    [Theory]
    [InlineData(12.5, -25.25, 37.75, 5, 8, -4)]
    [InlineData(-4.5, 6.25, -8.75, -41.5, -23.5, 13)]
    [InlineData(8.5, -17.25, 32.75, 0, 0, 0)]
    [InlineData(-0.1, 0.2, 0.3, -32.45, -17.45, 8.6)]
    public void PivotChangesOnlyTheCheckedTranslation(double cx, double cy, double cz,
        double x, double y, double z)
    {
        double[] center = [cx, cy, cz];
        byte[][] occurrences = EncodeOccurrences();
        byte[] fixedImage = FixedImage([occurrences[0]]);
        byte[] image = RotatingImage([occurrences[1], occurrences[2]], x, y, z);
        byte[] original = image.ToArray();
        Assert.True(SwissFacetDraft.MatchesImages(1, fixedImage, image, center));
        Assert.Equal(original, image);
        Assert.False(SwissFacetDraft.MatchesImages(1, fixedImage, image, [cx + 1, cy, cz]));
        Assert.False(SwissFacetDraft.MatchesImages(1, fixedImage, image.AsSpan(1), center));
        foreach (int offset in new[] { 0, 113, 145, 202, 210, 218, 225, 226, 300, 655 })
        {
            image[offset] ^= 0x80;
            Assert.False(SwissFacetDraft.MatchesImages(1, fixedImage, image, center));
            image[offset] ^= 0x80;
        }
    }

    [Fact]
    public void ExtremeCenterCannotEraseNeutralOffset()
    {
        byte[][] occurrences = EncodeOccurrences();
        byte[] fixedImage = FixedImage([occurrences[0]]);
        byte[] image = RotatingImage([occurrences[1], occurrences[2]], -32.75, -17.25, -1e30);
        var error = Assert.Throws<McpException>(() =>
            SwissFacetDraft.MatchesImages(1, fixedImage, image, [1e30, 0, 0]));
        Assert.Equal("SWISS_DIMENSION_PRECISION", error.Message);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 5)]
    [InlineData(4, 1)]
    [InlineData(5, 6)]
    [InlineData(6, 3)]
    public void ImagesMustMatchTheSelectedOccurrencesInStepOrder(int fixedMask, int otherMask)
    {
        double[] center = [12.5, -25.25, 37.75];
        byte[][] occurrences = EncodeOccurrences();
        byte[][] fixedParts = SelectOccurrences(occurrences, fixedMask);
        byte[][] rotatingParts = SelectOccurrences(occurrences, fixedMask ^ 7);
        byte[] x1 = FixedImage(fixedParts);
        byte[] b = RotatingImage(rotatingParts, 5, 8, -4);
        byte[] otherX1 = FixedImage(SelectOccurrences(occurrences, otherMask));
        byte[] otherB = RotatingImage(SelectOccurrences(occurrences, otherMask ^ 7), 5, 8, -4);

        Assert.True(SwissFacetDraft.MatchesImages(fixedMask, x1, b, center));
        Assert.False(SwissFacetDraft.MatchesImages(otherMask, x1, b, center));
        Assert.False(SwissFacetDraft.MatchesImages(fixedMask, otherX1, b, center));
        Assert.False(SwissFacetDraft.MatchesImages(fixedMask, x1, otherB, center));

        if (fixedParts.Length == 2)
        {
            byte[] reversedX1 = FixedImage([fixedParts[1], fixedParts[0]]);
            Assert.False(SwissFacetDraft.MatchesImages(fixedMask, reversedX1, b, center));
        }
        else
        {
            byte[] reversedB = RotatingImage([rotatingParts[1], rotatingParts[0]], 5, 8, -4);
            Assert.False(SwissFacetDraft.MatchesImages(fixedMask, x1, reversedB, center));
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(9)]
    public void ImagesRejectInvalidFixedMasks(int fixedMask)
    {
        byte[][] occurrences = EncodeOccurrences();
        byte[] x1 = FixedImage([occurrences[0]]);
        byte[] b = RotatingImage([occurrences[1], occurrences[2]], 5, 8, -4);

        Assert.False(SwissFacetDraft.MatchesImages(fixedMask, x1, b, [12.5, -25.25, 37.75]));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void ImagesMatchVariableAssemblyPosesForEachDistribution(int fixedMask)
    {
        double[] center = [12.5, -25.25, 37.75];
        (double[] Assembly, double[] B)[] poses =
        [
            (
                [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
                [-0.0, -0.0, -1, 37.75, 0, 1, 0, 25.25, 1, 0, 0, -12.5, 0, 0, 0, 1]
            ),
            (
                [0, -1, 0, 4, 1, 0, 0, -8, 0, 0, 1, 16, 0, 0, 0, 1],
                [-0.0, -0.0, -1, 21.75, 1, 0, 0, 17.25, 0, -1, 0, -8.5, 0, 0, 0, 1]
            ),
            (
                [1, 0, 0, -3, 0, 0.8, -0.6, 5, 0, 0.6, 0.8, 20, 0, 0, 0, 1],
                [-0.0, -0.6, -0.8, 17.75, 0, 0.8, -0.6, 30.25, 1, 0, 0, -15.5, 0, 0, 0, 1]
            )
        ];
        byte[][] occurrences = EncodeOccurrences();
        byte[][] fixedParts = SelectOccurrences(occurrences, fixedMask);
        byte[][] rotatingParts = SelectOccurrences(occurrences, fixedMask ^ 7);
        for (int i = 0; i < poses.Length; i++)
        {
            var pose = poses[i];
            var other = poses[(i + 1) % poses.Length];
            byte[] x1 = StepFacetImage.Combine(fixedParts, pose.Assembly, default);
            byte[] b = StepFacetImage.Combine(rotatingParts, pose.B, default);
            byte[] otherX1 = StepFacetImage.Combine(fixedParts, other.Assembly, default);
            byte[] otherB = StepFacetImage.Combine(rotatingParts, other.B, default);
            byte[] originalX1 = x1.ToArray();
            byte[] originalB = b.ToArray();

            Assert.True(SwissFacetDraft.MatchesImages(fixedMask, x1, b, center, pose.Assembly));
            Assert.False(SwissFacetDraft.MatchesImages(fixedMask, x1, b, [12.5, -25.25, 38.75], pose.Assembly));
            Assert.False(SwissFacetDraft.MatchesImages(fixedMask, otherX1, b, center, pose.Assembly));
            Assert.False(SwissFacetDraft.MatchesImages(fixedMask, x1, otherB, center, pose.Assembly));
            Assert.Equal(originalX1, x1);
            Assert.Equal(originalB, b);

            // Both selected entries are zero in all poses. Flip only their sign bits.
            byte[] changedX1 = x1.ToArray();
            changedX1[MatrixOffset + 3 * sizeof(double) - 1] ^= 0x80;
            byte[] changedB = b.ToArray();
            changedB[MatrixOffset + sizeof(double) - 1] ^= 0x80;
            Assert.False(SwissFacetDraft.MatchesImages(fixedMask, changedX1, b, center, pose.Assembly));
            Assert.False(SwissFacetDraft.MatchesImages(fixedMask, x1, changedB, center, pose.Assembly));

            // The first byte of the X translation is its least significant byte.
            changedX1 = x1.ToArray();
            changedX1[MatrixOffset + 12 * sizeof(double)] ^= 1;
            changedB = b.ToArray();
            changedB[MatrixOffset + 12 * sizeof(double)] ^= 1;
            Assert.False(SwissFacetDraft.MatchesImages(fixedMask, changedX1, b, center, pose.Assembly));
            Assert.False(SwissFacetDraft.MatchesImages(fixedMask, x1, changedB, center, pose.Assembly));
        }
    }

    [Theory]
    [InlineData(0, -1d)] // Reflection
    [InlineData(0, 2d)] // Scale
    [InlineData(1, 0.25)] // Shear
    [InlineData(3, double.NaN)]
    [InlineData(7, double.PositiveInfinity)]
    [InlineData(12, 0.25)]
    [InlineData(15, 0d)]
    public void ImagesRejectInvalidAssemblyEvenWhenImageMatricesAgree(int index, double value)
    {
        double[] center = [12.5, -25.25, 37.75];
        double[] assembly = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        byte[][] occurrences = EncodeOccurrences();
        byte[] x1 = StepFacetImage.Combine([occurrences[0]], assembly, default);
        byte[] b = StepFacetImage.Combine([occurrences[1], occurrences[2]],
            [-0.0, -0.0, -1, 37.75, 0, 1, 0, 25.25, 1, 0, 0, -12.5, 0, 0, 0, 1], default);

        assembly[index] = value;
        WriteMatrixValue(x1, index, value);
        if (index < 12)
        {
            int bIndex = index < 4 ? index + 8 : index;
            double bValue = index % 4 == 3 ? value - center[index / 4] : value;
            WriteMatrixValue(b, bIndex, bValue);
        }

        Assert.False(SwissFacetDraft.MatchesImages(1, x1, b, center, assembly));
    }

    [Fact]
    public void ImagesRejectAssemblyWithWrongMatrixLength()
    {
        byte[][] occurrences = EncodeOccurrences();
        byte[] x1 = FixedImage([occurrences[0]]);
        byte[] b = RotatingImage([occurrences[1], occurrences[2]], 5, 8, -4);

        Assert.False(SwissFacetDraft.MatchesImages(1, x1, b, [12.5, -25.25, 37.75], []));
    }

    private static void WriteMatrixValue(byte[] image, int rowMajorIndex, double value)
    {
        int columnMajorIndex = (rowMajorIndex % 4) * 4 + rowMajorIndex / 4;
        BinaryPrimitives.WriteDoubleLittleEndian(image.AsSpan(MatrixOffset + columnMajorIndex * sizeof(double)), value);
    }

    private static byte[][] SelectOccurrences(byte[][] occurrences, int mask) =>
        occurrences.Where((_, index) => (mask & (1 << index)) != 0).ToArray();

    private static byte[][] EncodeOccurrences()
    {
        // The three tetrahedra in pair-distinct, in STEP occurrence order.
        double[] p = [11, 22, 33], q = [16, 22, 33], r = [11, 29, 33], s = [11, 22, 44];
        double[] a = [-14, 9, 44], b = [-21, 9, 44], c = [-14, 14, 44], d = [-14, 9, 55];
        double[] e = [52, 1, 22], f = [52, 11, 22], g = [38, 1, 22], h = [52, 1, 44];
        static StepFacets.Triangle Face(params double[][] vertices) => new(0, [], vertices);
        return
        [
            StepFacetImage.Encode(new([68], 0, 0,
                [Face(p, r, q), Face(p, q, s), Face(p, s, r), Face(q, r, s)]), default),
            StepFacetImage.Encode(new([73], 0, 0,
                [Face(a, b, c), Face(a, c, d), Face(a, d, b), Face(c, b, d)]), default),
            StepFacetImage.Encode(new([186], 0, 0,
                [Face(f, g, h), Face(e, f, h), Face(e, g, f), Face(e, h, g)]), default)
        ];
    }

    private static byte[] FixedImage(byte[][] parts) =>
        StepFacetImage.Combine(parts,
            [0, -1, 0, 8.5, 1, 0, 0, -17.25, 0, 0, 1, 32.75, 0, 0, 0, 1], default);

    private static byte[] RotatingImage(byte[][] parts, double x, double y, double z) =>
        StepFacetImage.Combine(parts,
            [-0.0, -0.0, -1, x, 1, 0, 0, y, 0, -1, 0, z, 0, 0, 0, 1], default);

    private static SwissFacetDraft.Job CreateJob(byte[] source, string digest) =>
        new(source, digest, ManifestSha256,
            JsonSerializer.SerializeToElement(new
            {
                initialDeg = 90, designDeg = 0, centerInX1Mm = new[] { 12.5, -25.25, 37.75 }, thicknessMm = 10
            }),
            JsonSerializer.SerializeToElement(new
            {
                frame = "X1", units = "mm",
                matrixRowMajor = new[] { 0, -1, 0, 8.5, 1, 0, 0, -17.25, 0, 0, 1, 32.75, 0, 0, 0, 1 }
            }),
            JsonSerializer.SerializeToElement(new[]
            {
                new { nodeId = "/Items/0", branch = "fixed" },
                new { nodeId = "/Items/1", branch = "rotating" },
                new { nodeId = "/Items/2", branch = "rotating" }
            }));
}
