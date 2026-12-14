using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissFacetDraftTests
{
    private const int SourceLength = 5778;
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
        byte[] image = RotatingImage(x, y, z);
        byte[] original = image.ToArray();
        Assert.True(SwissFacetDraft.MatchesAxisB(image, center));
        Assert.Equal(original, image);
        Assert.False(SwissFacetDraft.MatchesAxisB(image, [cx + 1, cy, cz]));
        Assert.False(SwissFacetDraft.MatchesAxisB(image.AsSpan(1), center));
        foreach (int offset in new[] { 0, 113, 145, 202, 210, 218, 225, 226, 300, 655 })
        {
            image[offset] ^= 0x80;
            Assert.False(SwissFacetDraft.MatchesAxisB(image, center));
            image[offset] ^= 0x80;
        }
    }

    [Fact]
    public void ExtremeCenterCannotEraseNeutralOffset()
    {
        var image = RotatingImage(-32.75, -17.25, -1e30);
        var error = Assert.Throws<McpException>(() => SwissFacetDraft.MatchesAxisB(image, [1e30, 0, 0]));
        Assert.Equal("SWISS_DIMENSION_PRECISION", error.Message);
    }

    private static byte[] RotatingImage(double x, double y, double z)
    {
        // The two tetrahedra on B in pair-distinct, in STEP occurrence order.
        double[] a = [-14, 9, 44], b = [-21, 9, 44], c = [-14, 14, 44], d = [-14, 9, 55];
        double[] e = [52, 1, 22], f = [52, 11, 22], g = [38, 1, 22], h = [52, 1, 44];
        static StepFacets.Triangle Face(params double[][] vertices) => new(0, [], vertices);
        byte[] left = StepFacetImage.Encode(new([73], 0, 0,
            [Face(a, b, c), Face(a, c, d), Face(a, d, b), Face(c, b, d)]), default);
        byte[] right = StepFacetImage.Encode(new([186], 0, 0,
            [Face(f, g, h), Face(e, f, h), Face(e, g, f), Face(e, h, g)]), default);
        return StepFacetImage.Combine([left, right],
            [-0.0, -0.0, -1, x, 1, 0, 0, y, 0, -1, 0, z, 0, 0, 0, 1], default);
    }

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
