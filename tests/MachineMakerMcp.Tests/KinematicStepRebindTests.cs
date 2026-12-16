using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class KinematicStepRebindTests
{
    [Fact]
    public async Task ReorderedOccurrencesRequirePinnedPlacementConfirmationForChangedPayload()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("mm-step-rebind-");
        try
        {
            var oldFolder = folder.CreateSubdirectory("old");
            var newFolder = folder.CreateSubdirectory("new");
            var old = await Package(oldFolder, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.OSD", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.OSD",
                reversed: false, width: 10);
            var revised = await Package(newFolder, "cccccccccccccccccccccccccccccccc.OSD", "dddddddddddddddddddddddddddddddd.OSD",
                reversed: true, width: 12);
            var definition = JsonSerializer.SerializeToElement(new
            {
                name = "Synthetic revision",
                nodes = new object[]
                {
                    new { id = "Base", kind = "base" },
                    new { id = "Slide", parent = "Base", kind = "linear", origin = new[] { 1, 2, 3 },
                        address = "X", direction = new[] { 1, 0, 0 }, min = 0, max = 20, home = 4, design = 6,
                        image = new { path = old.Image, sha256 = old.ImagePin, frame = "machineDesign" } },
                    new { id = "Empty", parent = "Slide", kind = "fixed" }
                }
            });

            using var blocked = JsonDocument.Parse(await OsdTools.RebindStepModels(definition, old.Manifest, old.ManifestPin,
                revised.Manifest, revised.ManifestPin));
            Assert.Equal("blocked", blocked.RootElement.GetProperty("status").GetString());
            Assert.False(blocked.RootElement.TryGetProperty("draftArguments", out _));
            var proposal = Assert.Single(blocked.RootElement.GetProperty("bindings").EnumerateArray());
            Assert.Equal("placementConfirmationRequired", proposal.GetProperty("status").GetString());
            Assert.Equal("/Items/0", proposal.GetProperty("oldNodeId").GetString());
            Assert.Equal("/Items/1", proposal.GetProperty("newNodeId").GetString());
            Assert.Equal(revised.ImagePin, proposal.GetProperty("newSha256").GetString());

            var confirmation = JsonSerializer.SerializeToElement(new[] { new { target = "Slide", confirmPlacementSha256 = revised.ImagePin } });
            using var ready = JsonDocument.Parse(await OsdTools.RebindStepModels(definition, old.Manifest, old.ManifestPin,
                revised.Manifest, revised.ManifestPin, confirmation));
            Assert.Equal("ready", ready.RootElement.GetProperty("status").GetString());
            var nodes = ready.RootElement.GetProperty("draftArguments").GetProperty("definition").GetProperty("nodes");
            var slide = nodes[1];
            Assert.Equal(4, slide.GetProperty("home").GetInt32());
            Assert.Equal(6, slide.GetProperty("design").GetInt32());
            var image = slide.GetProperty("image");
            Assert.Equal(revised.Image, image.GetProperty("path").GetString());
            Assert.Equal(revised.ImagePin, image.GetProperty("sha256").GetString());
            Assert.Equal("machineDesign", image.GetProperty("frame").GetString());
            Assert.True(JsonElement.DeepEquals(definition.GetProperty("nodes")[2], nodes[2]));
            Assert.Equal(old.ImagePin, OsdTools.Hash(await File.ReadAllBytesAsync(old.Image)));

            var moved = await Package(folder.CreateSubdirectory("moved"), "cccccccccccccccccccccccccccccccc.OSD",
                "dddddddddddddddddddddddddddddddd.OSD", reversed: true, width: 12, translation: 3);
            var movedChoice = JsonSerializer.SerializeToElement(new[] { new { target = "Slide", confirmPlacementSha256 = moved.ImagePin } });
            using var rejected = JsonDocument.Parse(await OsdTools.RebindStepModels(definition, old.Manifest, old.ManifestPin,
                moved.Manifest, moved.ManifestPin, movedChoice));
            Assert.False(rejected.RootElement.TryGetProperty("draftArguments", out _));
            var rejectedBinding = Assert.Single(rejected.RootElement.GetProperty("bindings").EnumerateArray());
            Assert.Equal("placementRejected", rejectedBinding.GetProperty("status").GetString());
            Assert.Equal("osdMatrixChanged", rejectedBinding.GetProperty("reason").GetString());
        }
        finally { folder.Delete(true); }
    }

    private static async Task<(string Manifest, string ManifestPin, string Image, string ImagePin)> Package(
        DirectoryInfo directory, string file, string sibling, bool reversed, int width, int translation = 0)
    {
        byte[] mesh = Mesh(width, translation);
        byte[] otherMesh = Mesh(25);
        string image = Path.Combine(directory.FullName, file);
        await File.WriteAllBytesAsync(image, mesh);
        await File.WriteAllBytesAsync(Path.Combine(directory.FullName, sibling), otherMesh);
        string pin = OsdTools.Hash(mesh);
        var nodes = new[]
        {
            new { id = "", parent = (string?)null, name = "Machine", model = (string?)null },
            new { id = "/Items/0", parent = (string?)"", name = reversed ? "Housing" : "Table/Slide",
                model = (string?)(reversed ? sibling : file) },
            new { id = "/Items/1", parent = (string?)"", name = reversed ? "Table/Slide" : "Housing",
                model = (string?)(reversed ? file : sibling) }
        };
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "mm.assembly/1", units = reversed ? "mm" : "unknown", nodes,
            models = new[] { new { path = file, sha256 = pin, ch = "not_requested" },
                new { path = sibling, sha256 = OsdTools.Hash(otherMesh), ch = "not_requested" } },
            diagnostics = Array.Empty<object>()
        });
        string path = Path.Combine(directory.FullName, "pair.mm.json");
        await File.WriteAllBytesAsync(path, manifest);
        return (path, OsdTools.Hash(manifest), image, pin);
    }

    private static byte[] Mesh(int width, int translation = 0) => OsdMeshWriter.Encode(
        new OsdMesh([[0, 0, 0], [width, 0, 0], [0, 10, 0]], [[0, 1, 2]]),
        [1, 0, 0, translation, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1], "SprutCAM", [0.2, 0.3, 0.4], default);
}
