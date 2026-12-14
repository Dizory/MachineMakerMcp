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
