using System.Buffers.Binary;
using System.Security.Cryptography;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissFacetTests
{
    private const string SourceSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void PreservesDepthFirstOccurrencesAndEveryEncodedVertex()
    {
        var geometry = CreateGeometry();
        var (pin, files, images) = ExpectedPackage(geometry);

        var (parts, paths) = StepSession.PrepareSwissFacets(geometry, SourceSha256, pin, default);

        Assert.Collection(paths, path => Assert.Equal(new[] { 81, 24 }, path),
            path => Assert.Equal(new[] { 16, 24 }, path));
        Assert.Equal(new[] { "/Items/0/Items/0", "/Items/1/Items/0" }, parts.Select(part => part.NodeId));
        Assert.Equal(files.Select(file => file.File), parts.Select(part => part.Model));
        Assert.Equal(files.Select(file => file.Sha256), parts.Select(part => part.Sha256));
        Assert.NotEqual(parts[0].Sha256, parts[1].Sha256);
        Assert.Equal(27, parts[0].Points.Length);
        Assert.Equal(3, parts[1].Points.Length);
        Assert.NotEqual(geometry.Parts[0].Triangles[0].Points[0][0], parts[0].Points[0][0]);

        const int firstNormal = 239;
        const int vectorCommandSize = 1 + 3 * sizeof(float);
        for (int part = 0; part < parts.Length; part++)
        {
            for (int point = 0; point < parts[part].Points.Length; point++)
            {
                int command = firstNormal + vectorCommandSize * (point + point / 3 + 1);
                Assert.Equal(3, parts[part].Points[point].Length);
                for (int axis = 0; axis < 3; axis++)
                {
                    int offset = command + 1 + axis * sizeof(float);
                    double expected = BinaryPrimitives.ReadSingleLittleEndian(images[part].AsSpan(offset));
                    Assert.Equal(expected, parts[part].Points[point][axis]);
                }
            }
        }
    }

    [Fact]
    public void RejectsMismatchedManifestPin()
    {
        var geometry = CreateGeometry();
        var (pin, _, _) = ExpectedPackage(geometry);
        string wrongPin = (pin[0] == '0' ? "1" : "0") + pin[1..];

        var error = Assert.Throws<McpException>(() =>
            StepSession.PrepareSwissFacets(geometry, SourceSha256, wrongPin, default));

        Assert.Equal("STEP_MANIFEST_MISMATCH", error.Message);
    }

    [Fact]
    public void HonorsCancellation()
    {
        var geometry = CreateGeometry();
        var (pin, _, _) = ExpectedPackage(geometry);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            StepSession.PrepareSwissFacets(geometry, SourceSha256, pin, cancellation.Token));
    }

    private static StepFacets.Result CreateGeometry() =>
        new(1,
            [new([81, 24], 3, 100, Triangles(8.123456, 9)), new([16, 24], 3, 100, Triangles(-2.123456, 1))],
            [new([], 1, false), new([81], 2, false), new([81, 24], 3, true),
                new([16], 2, false), new([16, 24], 3, true)]);

    private static StepFacets.Triangle[] Triangles(double x, int count) =>
        Enumerable.Range(0, count).Select(i =>
            new StepFacets.Triangle(120 + i, [10, 20, 30], [[x, 2, 3], [x + 1, 2, 3], [x, 4, 3]])).ToArray();

    private static (string Pin, StepSession.FacetFile[] Files, byte[][] Images) ExpectedPackage(
        StepFacets.Result geometry)
    {
        var images = geometry.Parts.Select(part => StepFacetImage.Encode(part, default)).ToArray();
        string[] names = ["part-0001.osd", "part-0002.osd"];
        var files = geometry.Parts.Select((part, index) => new StepSession.FacetFile(
            part.Path, part.DefinitionId, part.SolidId, names[index], Digest(images[index]),
            images[index].Length, part.Triangles.Length)).ToArray();
        var manifest = StepFacetPackage.Build(geometry.Occurrences, files, SourceSha256, default);
        return (Digest(manifest.Bytes), files, images);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
