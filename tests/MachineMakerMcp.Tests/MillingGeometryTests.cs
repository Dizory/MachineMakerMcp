using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class MillingGeometryTests
{
    [Fact]
    public async Task AllLayoutsBuildManagedGeometryAndPublishExplicitKinematicNodes()
    {
        var catalog = MillingGeometryProfile.Catalog;
        Assert.Equal(12, catalog.Select(layout => layout.Id).Distinct().Count());
        foreach (var layout in catalog)
        {
            var plan = MillingGeometryGeneration.Prepare("Synthetic mill", layout.Id, null, default);
            var tree = KinematicTree.ForPreview(JsonSerializer.SerializeToElement(plan.Definition));
            Assert.Equal(layout.Name[0] - '0', tree.Nodes.Count(node => node.IsMotion));
            Assert.Single(tree.Nodes, node => node.Kind == "tool");
            Assert.Single(tree.Nodes, node => node.Kind == "workpiece");
            Assert.Equal(layout.Parts.Select(part => part.Id), plan.Models.Select(part => part.Id));
            Assert.All(plan.Models, model =>
            {
                Assert.Contains(tree.Nodes, node => node.Id == model.Owner && node.Kind is not ("tool" or "workpiece"));
                Assert.False(model.Osd.metadataOnly);
                Assert.True(AssemblyTools.IsRigid(model.Osd.matrixRowMajor));
                Assert.Equal(OsdTools.Hash(model.Bytes), model.Osd.sha256);
            });
        }

        const string layoutId = "MillMachine_3d_Z_Tool_YX_Workpiece";
        using var request = JsonDocument.Parse("""{"table":{"width":501,"height":70},"spindle":{"length":160}}""");
        var planWithOverrides = MillingGeometryGeneration.Prepare("Dimensioned mill", layoutId, request.RootElement, default);
        Assert.Equal(501, planWithOverrides.Dimensions["table"]["width"]);
        Assert.Equal(1000, planWithOverrides.Dimensions["table"]["length"]);
        var head = planWithOverrides.Models.Single(model => model.Id == "head");
        Assert.Equal(160d, head.Osd.min![2], 8);
        var table = planWithOverrides.Models.Single(model => model.Id == "table");
        Assert.Equal(501d, table.Osd.max![1] - table.Osd.min![1], 8);
        Assert.Equal(70d, table.Osd.max[2] - table.Osd.min[2], 8);

        using var invalid = JsonDocument.Parse("""{"spindle":{"width":1}}""");
        Assert.Equal("MILLING_GEOMETRY_DIMENSIONS: spindle", Assert.Throws<McpException>(() =>
            MillingGeometryGeneration.Prepare("Synthetic mill", layoutId, invalid.RootElement, default)).Message);

        if (!OperatingSystem.IsWindows()) return;
        using var output = JsonDocument.Parse(await OsdTools.GenerateMillingGeometry("Dimensioned mill", layoutId, request.RootElement));
        var result = output.RootElement;
        string folder = result.GetProperty("folder").GetString()!;
        var models = result.GetProperty("models").EnumerateArray().ToArray();
        try
        {
            var definition = result.GetProperty("draftArguments").GetProperty("definition");
            var tree = KinematicTree.ForPreview(definition, out var xml);
            Assert.False(result.GetProperty("nativeVerified").GetBoolean());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("machineCoreVersion").ValueKind);
            Assert.Equal(models.Length, xml.Descendants("ImageFile").Count());
            foreach (var model in models)
            {
                string path = model.GetProperty("path").GetString()!;
                string nodeId = model.GetProperty("nodeId").GetString()!;
                var image = tree.Nodes.Single(node => node.Id == nodeId).Image!;
                Assert.Equal(path, image.Path);
                Assert.Equal(OsdTools.Hash(File.ReadAllBytes(path)), image.Sha256);
            }
        }
        finally
        {
            foreach (var model in models) File.Delete(model.GetProperty("path").GetString()!);
            Directory.Delete(Path.Combine(folder, "Images"));
            Directory.Delete(folder);
        }
    }
}
