using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class MillingGeometryTests
{
    [Fact]
    public void SyntheticPartAcceptsItsDimensionsAndCanBePlacedInItsOwnerFrame()
    {
        const string layout = "MillMachine_3d_Z_Tool_YX_Workpiece";
        var catalog = MillingGeometryProfile.ReadParts("""
            {"id":"MillMachine_3d_Z_Tool_YX_Workpiece","version":1,"parts":[
              {"id":"ram","cylinder":false},{"id":"pin","cylinder":true}]}
            """, layout);
        using var request = JsonDocument.Parse("""{"ram":{"width":11,"length":23},"pin":{"diameter":5}}""");
        var dimensions = MillingGeometryProfile.ReadDimensions(request.RootElement, catalog);
        Assert.Equal(23, dimensions["ram"]["length"]);
        Assert.Equal(5, dimensions["pin"]["diameter"]);
        Assert.DoesNotContain("height", dimensions["ram"].Keys);

        using var invalid = JsonDocument.Parse("""{"pin":{"width":5}}""");
        Assert.Equal("MILLING_GEOMETRY_DIMENSIONS: pin", Assert.Throws<McpException>(() =>
            MillingGeometryProfile.ReadDimensions(invalid.RootElement, catalog)).Message);
        using var overflow = JsonDocument.Parse("""{"ram":{"length":100001}}""");
        Assert.Throws<McpException>(() => MillingGeometryProfile.ReadDimensions(overflow.RootElement, catalog));

        double width = dimensions["ram"]["width"], length = dimensions["ram"]["length"];
        var identity = new double[] { 1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1 };
        var source = OsdMeshWriter.Encode(new OsdMesh([[20,30,0],[20 + width,30,0],[20,30 + length,0]], [[0,1,2]]),
            identity, "The CAM", [0.2,0.3,0.4], default);
        source.AsSpan(0, 100).Clear();
        "OpenGL stream file (version 2.00)"u8.CopyTo(source);
        double[] ownerInverse = [1,0,0,-20, 0,1,0,-30, 0,0,1,0, 0,0,0,1];
        var local = MillingGeometryWorker.PlaceMesh(source, ownerInverse, default);
        var report = OsdExchange.Read(local, default, out _);
        Assert.Equal(new double[] { 0, 0, 0 }, report.min);
        Assert.Equal(new double[] { width, length, 0 }, report.max);
        Assert.Equal(3, report.surfaceVertices);
    }
}
