using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissOsdImageTests
{
    private const string Rotating = "/Items/0";
    private const string Fixed = "/Items/0/Items/0";
    private const string Extra = "/Items/1";

    [Fact]
    public void SkeletonUsesOnlyThePinnedPairAndKeepsManualBSettings()
    {
        var setup = JsonSerializer.SerializeToElement(new
        {
            initialDeg = 45.25, designDeg = 12.5, centerInX1Mm = new[] { 12.5, -25.25, 37.75 }, thicknessMm = 10
        });
        var job = SwissControlPair.Create(setup, default);
        Assert.Equal(SwissOsdDraft.ManifestPin, Digest(job.Manifest));
        var plan = SwissOsdDraft.Prepare(job, default);
        Assert.Equal(32.75, plan.Setup.EffectiveDeg);
        Assert.Equal(["AxisX1", "AxisB"], plan.Parts.Select(p => p.ParentId));
        var head = SwissControlPair.Prepare(new(setup, false, []), default);
        Assert.False(head.IncludeSpindles);
        Assert.Equal(2, head.Images.Count);
        var full = SwissControlPair.Prepare(new(setup, true, []), default);
        Assert.True(full.IncludeSpindles);
        Assert.Equal(4, full.Images.Count);
        Assert.Equal(head.Images["AxisX1"], full.Images["AxisX1"]);
        Assert.Equal(head.Images["AxisB"], full.Images["AxisB"]);
        Assert.Equal(job.Images[0], full.Images["AxisC1"]);
        Assert.Equal(job.Images[1], full.Images["AxisC2"]);
        var all = SwissControlPair.Prepare(new(setup, true, ["Base", "Y1", "Y2", "X2", "Z1", "Z2"]), default);
        Assert.Equal(10, all.Images.Count);
        Assert.Equal(10, all.Images.Values.Select(Digest).Distinct().Count());
        var partial = SwissControlPair.Prepare(new(setup, false, ["Z2", "Base"]), default);
        Assert.Equal(["AxisB", "AxisX1", "AxisZ2", "Base"], partial.Images.Keys.Order(StringComparer.Ordinal));
        Assert.Throws<InvalidDataException>(() => SwissControlPair.Prepare(new(setup, false, ["../Base"]), default));
        job.Images[1][^1] ^= 1;
        var error = Assert.Throws<McpException>(() => SwissOsdDraft.Prepare(job, default));
        Assert.Equal("SWISS_DRAFT_PROFILE", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WritesBranchLocalImagesInManifestOrderRegardlessOfAngle(bool metadataOnly)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package(metadataOnly: metadataOnly);
        using var neutral = await Create(package, Bindings("fixed"), 45, 45);
        using var positive = await Create(package, Bindings("fixed"), 90, 0);
        using var negative = await Create(package, Bindings("fixed"), 0, 90);

        foreach (var output in new[] { neutral, positive, negative })
        {
            double[] rotating = [0,0,-1,-36, 1,0,0,25, 0,-1,0,9, 0,0,0,1];
            double[] fixedPose = [0,-1,0,17, 1,0,0,23, 0,0,1,41, 0,0,0,1];
            Assert.Equal("mm.swiss-osd-images/1", output.Root.GetProperty("schema").GetString());
            Assert.Collection(output.Root.GetProperty("images").EnumerateArray(),
                image => AssertImage(output, image, package.Triangle, Rotating, "rotating",
                    "AxisB", rotating, "ok", 1),
                image => AssertImage(output, image, metadataOnly ? package.Metadata : package.Triangle,
                    Fixed, "fixed", "AxisX1", fixedPose, metadataOnly ? "METADATA_ONLY" : "ok",
                    metadataOnly ? 0 : 1));
        }

        foreach (string model in new[] { "AxisB.osd", "AxisX1.osd" })
        {
            byte[] baseline = File.ReadAllBytes(Path.Combine(neutral.Directory, model));
            Assert.Equal(baseline, File.ReadAllBytes(Path.Combine(positive.Directory, model)));
            Assert.Equal(baseline, File.ReadAllBytes(Path.Combine(negative.Directory, model)));
        }
    }

    [Theory]
    [InlineData(0, "fixed")]
    [InlineData(1, "fixed")]
    [InlineData(3, "fixed")]
    [InlineData(2, "rotating")]
    public async Task RejectsPackagesWithoutOneOccurrencePerBranch(int count, string secondBranch)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package(count);
        var exception = await Assert.ThrowsAsync<McpException>(async () =>
        {
            using var output = await Create(package, Bindings(secondBranch, count));
        });
        Assert.Equal("SWISS_OSD_PAIR_REQUIRED", exception.Message);
    }

    [Fact]
    public async Task RejectsModelBytesThatDoNotMatchManifestDigest()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package();
        File.WriteAllBytes(package.ModelPath, package.Metadata);
        var exception = await Assert.ThrowsAsync<McpException>(async () =>
        {
            using var output = await Create(package, Bindings("fixed"));
        });
        Assert.Equal("OSD_DIGEST_MISMATCH", exception.Message);
    }

    private static async Task<Output> Create(Package package, JsonElement bindings,
        int initial = 0, int design = 0)
    {
        var setup = JsonSerializer.SerializeToElement(new
        {
            initialDeg = initial,
            designDeg = design,
            centerInX1Mm = new[] { 8, -2, 5 },
            thicknessMm = 7
        });
        var assemblyToX1 = JsonSerializer.SerializeToElement(new
        {
            frame = "X1",
            units = "mm",
            matrixRowMajor = new[] { 0,-1,0,10, 1,0,0,20, 0,0,1,30, 0,0,0,1 }
        });
        return new Output(await OsdTools.CreateSwissOsdImages(package.ManifestPath, package.Pin,
            setup, assemblyToX1, bindings));
    }

    private static JsonElement Bindings(string secondBranch, int count = 2)
    {
        var bindings = new[]
        {
            new { nodeId = Rotating, branch = "rotating" },
            new { nodeId = Fixed, branch = secondBranch },
            new { nodeId = Extra, branch = "fixed" }
        };
        return JsonSerializer.SerializeToElement(bindings.Take(count).Reverse());
    }

    private static void AssertImage(Output output, JsonElement image, byte[] source, string node,
        string branch, string parent, double[] expected, string status, int snaps)
    {
        Assert.Equal(node, image.GetProperty("nodeId").GetString());
        Assert.Equal(branch, image.GetProperty("branch").GetString());
        Assert.Equal(parent, image.GetProperty("parentId").GetString());
        Assert.Equal(parent + ".osd", image.GetProperty("model").GetString());
        Assert.Equal(status, image.GetProperty("status").GetString());
        Assert.Equal(snaps, image.GetProperty("snapCount").GetInt32());
        Assert.Equal(Digest(source), image.GetProperty("sourceOsdSha256").GetString());
        byte[] file = File.ReadAllBytes(Path.Combine(output.Directory, parent + ".osd"));
        Assert.Equal(Digest(file), image.GetProperty("sha256").GetString());
        Assert.Equal(source[..106], file[..106]);
        Assert.Equal(source[234..], file[234..]);
        JsonElement matrix = image.GetProperty("localMatrixRowMajor");
        Assert.Equal(16, matrix.GetArrayLength());
        for (int row = 0; row < 4; row++)
            for (int column = 0; column < 4; column++)
            {
                double value = expected[4 * row + column];
                Assert.Equal(value, matrix[4 * row + column].GetDouble(), precision: 8);
                Assert.Equal(value, BinaryPrimitives.ReadDoubleLittleEndian(
                    file.AsSpan(106 + (4 * column + row) * sizeof(double))), precision: 8);
            }
    }

    private sealed class Output(string response) : IDisposable
    {
        private readonly JsonDocument document = JsonDocument.Parse(response);
        public JsonElement Root => document.RootElement;
        public string Directory => Root.GetProperty("directory").GetString()!;

        public void Dispose()
        {
            try
            {
                var folder = new DirectoryInfo(Directory);
                if (!folder.Name.StartsWith("MachineMakerSwissImages-", StringComparison.Ordinal) ||
                    !string.Equals(folder.Parent?.FullName, new DirectoryInfo(Path.GetTempPath()).FullName.TrimEnd('\\', '/'),
                        StringComparison.OrdinalIgnoreCase) || folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Unexpected test output directory.");
                File.Delete(Path.Combine(folder.FullName, "AxisX1.osd"));
                File.Delete(Path.Combine(folder.FullName, "AxisB.osd"));
                folder.Delete();
            }
            finally { document.Dispose(); }
        }
    }

    private sealed record Node(string Id, string? Parent, string Name, string? Model);

    private sealed class Package : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("mm-swiss-osd-images-test-");
        public string ManifestPath => Path.Combine(directory.FullName, "assembly.mm.json");
        public string ModelPath => Path.Combine(directory.FullName, "shared.osd");
        public string Pin { get; }
        public byte[] Triangle { get; } = SyntheticOsd(TriangleWithSnap());
        public byte[] Metadata { get; } = SyntheticOsd([5, 0]);

        public Package(int count = 2, bool metadataOnly = false)
        {
            File.WriteAllBytes(ModelPath, Triangle);
            if (metadataOnly) File.WriteAllBytes(Path.Combine(directory.FullName, "metadata.osd"), Metadata);
            Node[] occurrences =
            [
                new(Rotating, "", "Поворотная деталь", "shared.osd"),
                new(Fixed, Rotating, "Неподвижная деталь", metadataOnly ? "metadata.osd" : "shared.osd"),
                new(Extra, "", "Дополнительная деталь", "shared.osd")
            ];
            Node[] nodes = [new("", null, "Сборка", null), .. occurrences.Take(count)];
            var models = nodes
                .Where(node => node.Model is not null)
                .Select(node => node.Model)
                .Distinct()
                .Select(path => new
                {
                    path, sha256 = Digest(path == "metadata.osd" ? Metadata : Triangle), ch = "not_requested"
                });
            byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
                new { schema = "mm.assembly/1", units = "mm", nodes, models, diagnostics = Array.Empty<object>() },
                JsonSerializerOptions.Web);
            File.WriteAllBytes(ManifestPath, manifest);
            Pin = Digest(manifest);
        }

        public void Dispose() => directory.Delete(recursive: true);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] SyntheticOsd(byte[] payload)
    {
        double[] pose = [1,0,0,3, 0,1,0,-7, 0,0,1,11, 0,0,0,1];
        byte[] bytes = new byte[234 + payload.Length];
        "+ The CAM: OpenGL stream file (version 2.00)"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(101), 2);
        bytes[105] = 7;
        for (int row = 0; row < 4; row++)
            for (int column = 0; column < 4; column++)
                BinaryPrimitives.WriteDoubleLittleEndian(
                    bytes.AsSpan(106 + (4 * column + row) * sizeof(double)), pose[4 * row + column]);
        payload.CopyTo(bytes, 234);
        return bytes;
    }

    private static byte[] TriangleWithSnap()
    {
        const int primitiveLength = 5 + 13 * 3 + 1;
        byte[] bytes = new byte[primitiveLength + 49];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), 4);
        for (int vertex = 0; vertex < 3; vertex++)
        {
            int offset = 5 + 13 * vertex;
            bytes[offset] = 3;
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 1), vertex == 1 ? 1 : 0);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 5), vertex == 2 ? 1 : 0);
        }
        bytes[primitiveLength - 1] = 1;
        bytes[primitiveLength] = 8;
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(primitiveLength + 1), 2);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(primitiveLength + 25), 1);
        return bytes;
    }
}
