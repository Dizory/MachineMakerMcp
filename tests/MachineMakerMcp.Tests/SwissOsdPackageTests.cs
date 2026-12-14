using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissOsdPackageTests
{
    private const string Parent = "/Items/0";
    private const string Child = "/Items/0/Items/0";
    private const string Group = "/Items/1";
    private const string Repeat = "/Items/1/Items/0";
    private const string Metadata = "/Items/2";
    private const string Wire = "/Items/3";
    private const string Identity = "[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]";
    private const string IdentityPose = """{"frame":"X1","units":"mm","matrixRowMajor":""" + Identity + "}";
    private const string RotatedAssemblyPose = """
        {"frame":"X1","units":"mm","matrixRowMajor":[0,-1,0,10,1,0,0,20,0,0,1,30,0,0,0,1]}
        """;
    private const string FullBindings = """
        [
          {"nodeId":"/Items/3","branch":"fixed"},
          {"nodeId":"/Items/1/Items/0","branch":"fixed"},
          {"nodeId":"/Items/2","branch":"fixed"},
          {"nodeId":"/Items/0/Items/0","branch":"rotating"},
          {"nodeId":"/Items/0","branch":"fixed"}
        ]
        """;

    [Theory]
    [InlineData(7, 8, 3, 32, 62, 1, -62, 40)]
    [InlineData(9, 11, -1, 34, 68, -5, -71, 43)]
    [InlineData(11, 11, -5, 36, 74, -5, -71, 43)]
    public async Task LocalizesIndexedHolderPointsWhileKeepingTheFirstEightSnapsInPreview(
        int latheIndex, int axialIndex, int latheX, int latheY, int latheZ, int axialX, int axialY, int axialZ)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package(childSnaps: IndexedSnaps());
        JsonElement holderSnaps = HolderSnaps(Repeat, latheIndex, Child, axialIndex);
        using var response = JsonDocument.Parse(await Preview(package, RotatedAssemblyPose, initial: 90,
            holderSnaps: holderSnaps));
        JsonElement root = response.RootElement;
        JsonElement selection = root.GetProperty("holderSelection");
        Assert.True(JsonElement.DeepEquals(holderSnaps, selection.GetProperty("holderSnaps")));
        JsonElement points = selection.GetProperty("points");
        AssertMatrix(points.GetProperty("lathe7"), [latheX, latheY, latheZ]);
        AssertMatrix(points.GetProperty("axial11"), [axialX, axialY, axialZ]);

        var placements = root.GetProperty("placements").EnumerateArray()
            .ToDictionary(placement => placement.GetProperty("nodeId").GetString()!);
        foreach (string nodeId in new[] { Repeat, Child })
        {
            JsonElement placement = placements[nodeId];
            Assert.Equal(12, placement.GetProperty("snapCount").GetInt32());
            Assert.Equal(8, placement.GetProperty("snapPreview").GetArrayLength());
            Assert.True(placement.GetProperty("hasMoreSnaps").GetBoolean());
            for (int i = 0; i < 8; i++)
                AssertMatrix(SnapPosition(placement, i), nodeId == Repeat
                    ? [17 - 2 * i, 25 + i, 41 + 3 * i]
                    : [17 - 2 * i, -38 - 3 * i, 32 + i]);
        }
    }

    [Theory]
    [InlineData(10, 8)]
    [InlineData(8, 10)]
    [InlineData(int.MaxValue, 8)]
    [InlineData(8, -1)]
    public async Task RejectsInvalidSourceSnapIndicesForEitherHolder(int latheIndex, int axialIndex)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package(childSnaps: IndexedSnaps());
        await AssertError("SWISS_HOLDER_SNAP_SOURCE",
            () => Preview(package, holderSnaps: HolderSnaps(Repeat, latheIndex, Child, axialIndex)));
    }

    [Theory]
    [InlineData(45, 45, 0)]
    [InlineData(90, 0, 90)]
    [InlineData(0, 90, -90)]
    public async Task PlacesEachOccurrenceInManifestOrderUsingItsOwnAssemblyMatrix(
        int initial, int design, int effective)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package();
        using var response = JsonDocument.Parse(await Preview(package, RotatedAssemblyPose,
            initial: initial, design: design));
        JsonElement root = response.RootElement;
        Assert.Equal("X1", root.GetProperty("frame").GetString());
        Assert.Equal("mm", root.GetProperty("units").GetString());
        Assert.Equal((double)effective, root.GetProperty("effectiveDeg").GetDouble());
        Assert.Equal(package.Pin, root.GetProperty("manifestSha256").GetString());
        Assert.False(root.GetProperty("camVerified").GetBoolean());
        Assert.False(root.GetProperty("motionChecked").GetBoolean());
        Assert.False(root.GetProperty("chChecked").GetBoolean());

        double[] parent = [0,-1,0,-15, 1,0,0,120, 0,0,1,25, 0,0,0,1];
        double[] child = [0,-1,0,17, 1,0,0,23, 0,0,1,41, 0,0,0,1];
        double[] rotatedChild = effective switch
        {
            90 => [0,-1,0,17, 0,0,-1,-38, 1,0,0,30, 0,0,0,1],
            -90 => [0,-1,0,17, 0,0,1,34, -1,0,0,-20, 0,0,0,1],
            _ => child
        };
        double[] metadata = [0,-1,0,8, 1,0,0,21, 0,0,1,33, 0,0,0,1];
        double[] wire = [0,-1,0,10, 1,0,0,20, 0,0,1,30, 0,0,0,1];

        Assert.Collection(root.GetProperty("placements").EnumerateArray(),
            entry => AssertPlacement(entry, package, Parent, "parent.osd", "fixed", "AxisX1", "ok", 0, parent, parent),
            entry => AssertPlacement(entry, package, Child, "child.osd", "rotating", "AxisB", "ok", 1, child, rotatedChild),
            entry => AssertPlacement(entry, package, Repeat, "child.osd", "fixed", "AxisX1", "ok", 1, child, child),
            entry => AssertPlacement(entry, package, Metadata, "metadata.osd", "fixed", "AxisX1",
                "METADATA_ONLY", 0, metadata, metadata),
            entry => AssertPlacement(entry, package, Wire, "wire.osd", "fixed", "AxisX1",
                "NO_SURFACE", 0, wire, wire));
    }

    [Fact]
    public async Task LocalizesHolderPointsFromTwoOccurrencesOfTheSameModel()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package();
        JsonElement holderSnaps = HolderSnaps(Repeat, 0, Child);
        using var baseline = JsonDocument.Parse(await Preview(package, RotatedAssemblyPose, initial: 90));
        using var response = JsonDocument.Parse(await Preview(package, RotatedAssemblyPose, initial: 90,
            holderSnaps: holderSnaps));
        Assert.False(baseline.RootElement.TryGetProperty("holderSelection", out _));
        var properties = baseline.RootElement.EnumerateObject().ToDictionary(property => property.Name,
            property => property.Value);
        foreach (var property in response.RootElement.EnumerateObject())
        {
            if (property.Name == "holderSelection") continue;
            Assert.True(properties.Remove(property.Name, out var original));
            Assert.True(JsonElement.DeepEquals(original, property.Value), property.Name);
        }
        Assert.Empty(properties);

        JsonElement selection = response.RootElement.GetProperty("holderSelection");
        Assert.Equal(new[] { "holderSnaps", "localization", "points" },
            selection.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.True(JsonElement.DeepEquals(holderSnaps, selection.GetProperty("holderSnaps")));
        JsonElement points = selection.GetProperty("points");
        Assert.Equal(new[] { "axial11", "frame", "lathe7", "units" },
            points.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal("X1", points.GetProperty("frame").GetString());
        Assert.Equal("mm", points.GetProperty("units").GetString());
        AssertMatrix(points.GetProperty("lathe7"), [17, 25, 41]);
        AssertMatrix(points.GetProperty("axial11"), [17, -38, 32]);
        var placements = response.RootElement.GetProperty("placements").EnumerateArray()
            .ToDictionary(placement => placement.GetProperty("nodeId").GetString()!);
        Assert.True(JsonElement.DeepEquals(points.GetProperty("lathe7"), SnapPosition(placements[Repeat])));
        Assert.True(JsonElement.DeepEquals(points.GetProperty("axial11"), SnapPosition(placements[Child])));

        using var localization = JsonDocument.Parse(SwissTools.LocalizeSwissHolders(Setup(90, 0), points));
        Assert.True(JsonElement.DeepEquals(localization.RootElement, selection.GetProperty("localization")));
    }

    [Theory]
    [InlineData("/Items/9", 0, Child, 8, 1)]
    [InlineData(Child, 0, Repeat, 8, 1)]
    [InlineData(Repeat, 0, Repeat, 8, 1)]
    [InlineData(Repeat, 1, Child, 8, 1)]
    [InlineData(Repeat, 9, Child, 8, 9)]
    [InlineData(Repeat, 0, Child, 9, 1)]
    [InlineData(Repeat, 0, Child, 10, 1)]
    public async Task RejectsHolderSnapsOutsideTheRequestedBranchOrPointSource(
        string latheNode, int index, string axialNode, byte snapOpcode, int snapCount)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package(childSnaps: Enumerable.Repeat(Snap(snapOpcode), snapCount)
            .SelectMany(snap => snap).ToArray());
        await AssertError("SWISS_HOLDER_SNAP_SOURCE",
            () => Preview(package, holderSnaps: HolderSnaps(latheNode, index, axialNode)));
    }

    [Theory]
    [InlineData("null", "POSE_FORMAT")]
    [InlineData("{}", "POSE_FORMAT")]
    [InlineData("[null]", "POSE_FORMAT")]
    [InlineData("""[{"nodeId":"/Items/0","branch":1}]""", "POSE_FORMAT")]
    [InlineData("""[{"nodeId":"/Items/0","branch":"Fixed"}]""", "SWISS_B_BRANCH")]
    [InlineData("""[{"nodeId":"/Items/9","branch":"fixed"}]""", "POSE_SOURCE")]
    [InlineData("""[{"nodeId":"/Items/1","branch":"fixed"}]""", "POSE_SOURCE")]
    [InlineData("""[{"nodeId":"/Items/0","branch":"fixed"},{"nodeId":"/Items/0","branch":"rotating"}]""", "POSE_DUPLICATE")]
    [InlineData("[]", "POSE_INCOMPLETE")]
    [InlineData("""[{"nodeId":"/Items/0","branch":"fixed"}]""", "POSE_INCOMPLETE")]
    public async Task RejectsInvalidBindings(string bindings, string code)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package();
        await AssertError(code, () => Preview(package, bindings: bindings));
    }

    [Theory]
    [InlineData("null", "POSE_FORMAT")]
    [InlineData("""{"frame":"x1","units":"mm","matrixRowMajor":""" + Identity + "}", "POSE_FRAME")]
    [InlineData("""{"frame":"X1","units":"inch","matrixRowMajor":""" + Identity + "}", "POSE_UNITS")]
    [InlineData("""{"frame":"X1","units":"mm","matrixRowMajor":[1,2,3]}""", "POSE_MATRIX")]
    [InlineData("""{"frame":"X1","units":"mm","matrixRowMajor":[2,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]}""", "POSE_MATRIX")]
    [InlineData("""{"frame":"X1","units":"mm","matrixRowMajor":[-1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]}""", "POSE_MATRIX")]
    [InlineData("""{"frame":"X1","units":"mm","matrixRowMajor":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,1,1]}""", "POSE_MATRIX")]
    [InlineData("""{"frame":"X1","units":"mm","matrixRowMajor":[1,0,0,1e999,0,1,0,0,0,0,1,0,0,0,0,1]}""", "POSE_MATRIX")]
    public async Task RejectsInvalidAssemblyTransform(string pose, string code)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package();
        await AssertError(code, () => Preview(package, pose));
    }

    [Fact]
    public async Task RejectsChangedModelAndManifestBytes()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var package = new Package();
        File.AppendAllText(package.Path, "\n");
        await AssertError("LAYOUT_MANIFEST_MISMATCH", () => Preview(package));

        using var secondPackage = new Package();
        string modelPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(secondPackage.Path)!, "child.osd");
        File.WriteAllBytes(modelPath, SyntheticOsd(Primitive(4, 3), Translation(0, 0, 0)));
        await AssertError("OSD_DIGEST_MISMATCH", () => Preview(secondPackage));
    }

    [Fact]
    public async Task RequiresMillimetresAndRigidSourceMatrices()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var unknownUnits = new Package(units: "unknown");
        await AssertError("OSD_PACKAGE_UNITS", () => Preview(unknownUnits));

        double[] scaled = Translation(3, -7, 11);
        scaled[0] = 2;
        using var nonRigid = new Package(childMatrix: scaled);
        await AssertError("OSD_SOURCE_MATRIX", () => Preview(nonRigid));
    }

    private static async Task AssertError(string code, Func<Task<string>> preview)
    {
        var exception = await Assert.ThrowsAsync<McpException>(preview);
        Assert.Equal(code, exception.Message);
    }

    private static JsonElement Setup(int initial, int design) =>
        JsonSerializer.SerializeToElement(new
        {
            initialDeg = initial,
            designDeg = design,
            centerInX1Mm = new[] { 8, -2, 5 },
            thicknessMm = 7
        });

    private static JsonElement HolderSnaps(string latheNode, int latheIndex, string axialNode, int axialIndex = 0) =>
        JsonSerializer.SerializeToElement(new
        {
            lathe7 = new { nodeId = latheNode, index = latheIndex },
            axial11 = new { nodeId = axialNode, index = axialIndex }
        });

    private static JsonElement SnapPosition(JsonElement placement, int index = 0) =>
        placement.GetProperty("snapPreview")[index].GetProperty("geometry").GetProperty("position");

    private static async Task<string> Preview(Package package, string pose = IdentityPose,
        string bindings = FullBindings, int initial = 0, int design = 0, JsonElement? holderSnaps = null)
    {
        using var transform = JsonDocument.Parse(pose);
        using var branchBindings = JsonDocument.Parse(bindings);
        JsonElement setup = Setup(initial, design);
        return await OsdTools.PreviewSwissOsdPackage(package.Path, package.Pin, setup,
            transform.RootElement, branchBindings.RootElement, holderSnaps: holderSnaps);
    }

    private static void AssertPlacement(JsonElement value, Package package, string nodeId, string model,
        string branch, string parentId, string status, int snapCount, double[] neutral, double[] placed)
    {
        Assert.Equal(nodeId, value.GetProperty("nodeId").GetString());
        Assert.Equal(model, value.GetProperty("model").GetString());
        Assert.Equal(package.Digests[model], value.GetProperty("sha256").GetString());
        Assert.Equal(branch, value.GetProperty("branch").GetString());
        Assert.Equal(parentId, value.GetProperty("parentId").GetString());
        Assert.Equal(status, value.GetProperty("status").GetString());
        Assert.Equal(snapCount, value.GetProperty("snapCount").GetInt32());
        AssertMatrix(value.GetProperty("neutralMatrixRowMajor"), neutral);
        AssertMatrix(value.GetProperty("matrixRowMajor"), placed);
    }

    private static void AssertMatrix(JsonElement value, double[] expected)
    {
        Assert.Equal(expected.Length, value.GetArrayLength());
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], value[i].GetDouble(), precision: 8);
    }

    private sealed record Node(string Id, string? Parent, string? Name, string? Model);

    private sealed class Package : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("mm-swiss-osd-");
        public string Path => System.IO.Path.Combine(directory.FullName, "assembly.mm.json");
        public string Pin { get; }
        public Dictionary<string, string> Digests { get; } = new(StringComparer.Ordinal);

        public Package(string units = "mm", double[]? childMatrix = null, byte[]? childSnaps = null)
        {
            Add("child.osd", [.. Primitive(4, 3), .. (childSnaps ?? Snap(8))],
                childMatrix ?? Translation(3, -7, 11));
            Add("parent.osd", Primitive(4, 3), Translation(100, 25, -5));
            Add("metadata.osd", [5, 0], Translation(1, 2, 3));
            Add("wire.osd", Primitive(1, 2), Translation(0, 0, 0));
            Node[] nodes =
            [
                new("", null, "Assembly", null),
                new(Parent, "", "Parent image", "parent.osd"),
                new(Child, Parent, "Child image", "child.osd"),
                new(Group, "", "Group", null),
                new(Repeat, Group, "Repeated image", "child.osd"),
                new(Metadata, "", "Metadata", "metadata.osd"),
                new(Wire, "", "Wire", "wire.osd")
            ];
            var models = Digests.Select(entry => new { path = entry.Key, sha256 = entry.Value, ch = "not_requested" });
            byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
                new { schema = "mm.assembly/1", units, nodes, models, diagnostics = Array.Empty<object>() },
                JsonSerializerOptions.Web);
            File.WriteAllBytes(Path, manifest);
            Pin = Digest(manifest);
        }

        private void Add(string name, byte[] payload, double[] matrix)
        {
            byte[] bytes = SyntheticOsd(payload, matrix);
            File.WriteAllBytes(System.IO.Path.Combine(directory.FullName, name), bytes);
            Digests.Add(name, Digest(bytes));
        }

        public void Dispose() => directory.Delete(recursive: true);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static double[] Translation(double x, double y, double z) =>
        [1,0,0,x, 0,1,0,y, 0,0,1,z, 0,0,0,1];

    private static byte[] SyntheticOsd(byte[] payload, double[] matrix)
    {
        const int matrixOffset = 105, payloadOffset = 234;
        byte[] bytes = new byte[payloadOffset + payload.Length];
        "+ The CAM: OpenGL stream file (version 2.00)"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(101), 2);
        bytes[matrixOffset] = 7;
        for (int row = 0; row < 4; row++)
            for (int column = 0; column < 4; column++)
                BinaryPrimitives.WriteDoubleLittleEndian(
                    bytes.AsSpan(matrixOffset + 1 + (4 * column + row) * sizeof(double)),
                    matrix[4 * row + column]);
        payload.CopyTo(bytes, payloadOffset);
        return bytes;
    }

    private static byte[] Primitive(int mode, int vertices)
    {
        byte[] bytes = new byte[5 + 13 * vertices + 1];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), mode);
        for (int i = 0; i < vertices; i++)
        {
            int offset = 5 + 13 * i;
            bytes[offset] = 3;
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 1), i == 1 ? 1 : 0);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 5), i == 2 ? 1 : 0);
        }
        bytes[^1] = 1;
        return bytes;
    }

    private static byte[] IndexedSnaps() =>
        Enumerable.Range(0, 12)
            .SelectMany(index => index == 10 ? Snap(9) : Snap(8, 2 + index, 2 * index, 3 * index))
            .ToArray();

    private static byte[] Snap(byte opcode, double x = 2, double y = 0, double z = 0)
    {
        int valueCount = opcode switch
        {
            8 => 6,
            9 => 9,
            10 => 13,
            _ => throw new ArgumentOutOfRangeException(nameof(opcode))
        };
        var snap = new byte[1 + valueCount * sizeof(double)];
        snap[0] = opcode;
        BinaryPrimitives.WriteDoubleLittleEndian(snap.AsSpan(1), x);
        BinaryPrimitives.WriteDoubleLittleEndian(snap.AsSpan(9), y);
        BinaryPrimitives.WriteDoubleLittleEndian(snap.AsSpan(17), z);
        BinaryPrimitives.WriteDoubleLittleEndian(snap.AsSpan(25), 1);
        return snap;
    }
}
