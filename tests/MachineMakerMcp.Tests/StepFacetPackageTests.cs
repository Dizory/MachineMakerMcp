using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class StepFacetPackageTests
{
    private static readonly string Digest = new('a', 64);
    private static readonly StepStructure.Occurrence[] Tree =
    [
        new([], 1, false),
        new([92], 2, false), new([92, 68], 3, true), new([92, 73], 4, true),
        new([97], 2, false), new([97, 68], 3, true), new([97, 73], 4, true),
        new([103], 3, true)
    ];

    private static StepSession.FacetFile[] Images() =>
        Tree.Where(o => o.Leaf).Select((o, index) => new StepSession.FacetFile(
            o.Path, o.DefinitionId, 20, $"part-{index + 1:D4}.osd", Digest, 448, 4)).ToArray();

    [Fact]
    public void RepeatedDefinitionsKeepSeparateParentsAndFiles()
    {
        var images = Images();
        var result = StepFacetPackage.Build(Tree, images, Digest, default);
        Assert.Equal(new[] { "", "/Items/0", "/Items/0/Items/0", "/Items/0/Items/1", "/Items/1",
            "/Items/1/Items/0", "/Items/1/Items/1", "/Items/2" }, result.Nodes.Select(n => n.NodeId));
        Assert.Equal(images.Select(i => i.File), result.Nodes.Where(n => n.Model != null).Select(n => n.Model));
        using var json = JsonDocument.Parse(result.Bytes);
        var nodes = json.RootElement.GetProperty("nodes");
        Assert.Equal(Digest, nodes[0].GetProperty("name").GetString());
        Assert.Equal("/Items/1", nodes[5].GetProperty("parent").GetString());
        Assert.Null(nodes[4].GetProperty("model").GetString());
        Assert.Equal(result.Bytes, StepFacetPackage.Build(Tree, Images(), Digest, default).Bytes);
        Assert.NotEqual(result.Bytes, StepFacetPackage.Build(Tree, images, new string('b', 64), default).Bytes);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("wrong-parent")]
    [InlineData("definition")]
    [InlineData("filename")]
    [InlineData("skip-level")]
    public void RejectsMismatchedFilesAndBranches(string change)
    {
        var tree = Tree.ToArray();
        var images = Images();
        switch (change)
        {
            case "missing": images = images[..^1]; break;
            case "extra": images = [.. images, images[0]]; break;
            case "wrong-parent": images[2] = images[2] with { Path = [92, 68] }; break;
            case "definition": images[1] = images[1] with { DefinitionId = 3 }; break;
            case "filename": images[1] = images[1] with { File = images[0].File }; break;
            case "skip-level": tree[1] = tree[1] with { Path = [88, 92] }; break;
        }
        var error = Assert.Throws<McpException>(() => StepFacetPackage.Build(tree, images, Digest, default));
        Assert.Equal("STEP_OUTPUT_INVALID", error.Message);
    }

    [Fact]
    public void AssemblyValidatorChecksSerializedModelDigests()
    {
        var images = Images();
        images[0] = images[0] with { Sha256 = "truncated" };
        var error = Assert.Throws<McpException>(() => StepFacetPackage.Build(Tree, images, Digest, default));
        Assert.Equal("ASSEMBLY_MODEL", error.Message);
    }
}
