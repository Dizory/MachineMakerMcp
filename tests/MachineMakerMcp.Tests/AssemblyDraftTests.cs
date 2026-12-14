using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class AssemblyDraftTests : IDisposable
{
    private const string NodeId = "/Items/0";
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-assembly-draft-");
    private string ManifestPath => Path.Combine(folder.FullName, "assembly.mm.json");

    [Fact]
    public async Task PassesCollisionPairsToTheDraftWriter()
    {
        var digest = await WriteManifest();
        var pairs = JsonSerializer.SerializeToElement(new[] { new { node1 = "AxisZ", node2 = "AxisZ" } });
        var error = await Assert.ThrowsAsync<McpException>(() =>
            AssemblyDraftTools.CreateMillingDraftFromAssembly(ManifestPath, Layout(digest), Points(), Poses(),
                default, collisionPairs: pairs));
        Assert.Equal("COLLISION_PAIR_SAME_NODE", error.Message);
    }

    [Fact]
    public async Task RequiresManifestPin()
    {
        await WriteManifest();

        await Rejects("LAYOUT_PIN_REQUIRED", Layout());
    }

    [Fact]
    public async Task RejectsPinAfterManifestBytesChange()
    {
        var digest = await WriteManifest();
        await File.AppendAllTextAsync(ManifestPath, "\n");

        await Rejects("LAYOUT_MANIFEST_MISMATCH", Layout(digest));
    }

    [Fact]
    public async Task RejectsMalformedPin()
    {
        await WriteManifest();

        await Rejects("LAYOUT_FORMAT", Layout("invalid"));
    }

    [Fact]
    public async Task RejectsManifestWithUnknownUnits()
    {
        var digest = await WriteManifest(units: "unknown");

        await Rejects("POSE_UNITS", Layout(digest));
    }

    [Theory]
    [InlineData("Base", "mm", NodeId, 1, "POSE_FRAME")]
    [InlineData("assembly-zero", "inch", NodeId, 1, "POSE_UNITS")]
    [InlineData("assembly-zero", "mm", "/Items/9", 1, "POSE_SOURCE")]
    [InlineData("assembly-zero", "mm", NodeId, 2, "POSE_MATRIX")]
    public async Task RejectsInvalidAssemblyPoses(string frame, string units, string nodeId, double xScale, string error)
    {
        var digest = await WriteManifest();

        await Rejects(error, Layout(digest), poses: Poses(frame, units, nodeId, xScale));
    }

    [Fact]
    public async Task RejectsIncompleteAssemblyPoses()
    {
        var digest = await WriteManifest();
        var poses = JsonSerializer.SerializeToElement(new
        {
            frame = "assembly-zero", units = "mm", placements = Array.Empty<object>()
        });

        await Rejects("POSE_INCOMPLETE", Layout(digest), poses: poses);
    }

    [Theory]
    [InlineData("Base", "mm", 3)]
    [InlineData("assembly-zero", "inch", 3)]
    [InlineData("assembly-zero", "mm", 2)]
    public async Task RejectsInvalidReferencePoints(string frame, string units, int tableCoordinates)
    {
        var digest = await WriteManifest();
        var points = JsonSerializer.SerializeToElement(new
        {
            frame, units, spindleFace = new[] { 10, 20, 30 }, tableCenter = new int[tableCoordinates]
        });

        await Rejects("REFERENCE_FORMAT", Layout(digest), points: points);
    }

    [Theory]
    [InlineData("/Items/9", "FIXED_NODE")]
    [InlineData(NodeId, "FIXED_TARGET")]
    public async Task RejectsInvalidFixedAssignment(string fixedNodeId, string error)
    {
        var digest = await WriteManifest();

        await Rejects(error, Layout(digest), fixedNodeIds: [fixedNodeId]);
    }

    [Fact]
    public async Task RejectsLayoutWithXDirectlyUnderBase()
    {
        var digest = await WriteManifest();

        await Rejects("TEMPLATE_TREE", Layout(digest, xParent: "Base"));
    }

    private async Task Rejects(string expected, JsonElement layout, JsonElement? points = null,
        JsonElement? poses = null, string[]? fixedNodeIds = null)
    {
        var exception = await Assert.ThrowsAsync<McpException>(() =>
            AssemblyDraftTools.CreateMillingDraftFromAssembly(ManifestPath, layout, points ?? Points(),
                poses ?? Poses(), default, fixedNodeIds: fixedNodeIds));

        Assert.Equal(expected, exception.Message);
    }

    private async Task<string> WriteManifest(string units = "mm")
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "mm.assembly/1", units,
            nodes = new[]
            {
                new { id = "", parent = (string?)null, name = "Base", model = (string?)null },
                new { id = NodeId, parent = (string?)"", name = "Part", model = (string?)"part.osd" }
            },
            models = new[] { new { path = "part.osd", sha256 = (string?)null, ch = "not_requested" } },
            diagnostics = Array.Empty<object>()
        });
        await File.WriteAllBytesAsync(ManifestPath, bytes);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static JsonElement Layout(string? digest = null, string xParent = "Y")
    {
        var layout = new Dictionary<string, object>
        {
            ["nodes"] = new[]
            {
                new { id = "Base", parent = (string?)null },
                new { id = "X", parent = (string?)xParent },
                new { id = "Y", parent = (string?)"Base" },
                new { id = "Z", parent = (string?)"Base" }
            },
            ["bindings"] = new[] { new { nodeId = NodeId, target = "X" } }
        };
        if (digest is not null)
            layout["manifestSha256"] = digest;
        return JsonSerializer.SerializeToElement(layout);
    }

    private static JsonElement Points() => JsonSerializer.SerializeToElement(new
    {
        frame = "assembly-zero", units = "mm", spindleFace = new[] { 10, 20, 30 }, tableCenter = new[] { 40, 50, 60 }
    });

    private static JsonElement Poses(string frame = "assembly-zero", string units = "mm", string nodeId = NodeId,
        double xScale = 1) => JsonSerializer.SerializeToElement(new
    {
        frame, units,
        placements = new[]
        {
            new { nodeId, matrixRowMajor = new[] { xScale, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 } }
        }
    });

    public void Dispose() => folder.Delete(recursive: true);
}
