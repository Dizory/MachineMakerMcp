using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class OsdMeshWriterTests
{
    private static readonly double[] Identity =
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1
    ];
    private static readonly double[] Rgb = [0.25, 0.5, 0.75];

    [Theory]
    [InlineData("The CAM", "+ The CAM")]
    [InlineData("SprutCAM", "+SprutCAM")]
    public void WritesV2FileWithLocalBoxAndColumnMajorPlacement(string signature, string prefix)
    {
        double[][] vertices = [[0, 0, 0], [2.1, 0, 0], [0, 4, 5], [100, 100, 100]];
        var mesh = new OsdMesh(vertices, [[0, 1, 2]]);
        double[] pose =
        [
            0, -1, 0, 10,
            1, 0, 0, 20,
            0, 0, 1, 30,
            0, 0, 0, 1
        ];
        byte[] image = OsdMeshWriter.Encode(mesh, pose, signature, Rgb, default);

        Assert.StartsWith($"{prefix}: OpenGL stream file (version 2.00)", Encoding.ASCII.GetString(image[..101]));
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(101)));
        Assert.Equal((byte)6, image[105]);
        Assert.Equal(new double[] { 0, 0, 0, (float)2.1, 4, 5 },
            Enumerable.Range(0, 6).Select(i => BinaryPrimitives.ReadDoubleLittleEndian(image.AsSpan(106 + i * 8))));
        Assert.Equal(new byte[16], image[154..170]);
        Assert.Equal((byte)7, image[170]);
        Assert.Equal(new double[] { 0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 1, 0, 10, 20, 30, 1 },
            Enumerable.Range(0, 16).Select(i => BinaryPrimitives.ReadDoubleLittleEndian(image.AsSpan(171 + i * 8))));
        Assert.Equal((byte)0, image[299]);
        Assert.Equal(4, BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(300)));
        Assert.Equal((byte)4, image[304]);
        Assert.Equal(new float[] { 0.25f, 0.5f, 0.75f },
            Enumerable.Range(0, 3).Select(i => BinaryPrimitives.ReadSingleLittleEndian(image.AsSpan(305 + i * 4))));
        Assert.Equal((byte)2, image[317]);
        float normalY = BinaryPrimitives.ReadSingleLittleEndian(image.AsSpan(322));
        float normalZ = BinaryPrimitives.ReadSingleLittleEndian(image.AsSpan(326));
        Assert.InRange(normalY, -0.781f, -0.780f);
        Assert.InRange(normalZ, 0.624f, 0.625f);

        using var result = JsonDocument.Parse(OsdExchange.Compare(image, image, default));
        Assert.True(result.RootElement.GetProperty("sameBytes").GetBoolean());
        JsonElement summary = result.RootElement.GetProperty("before");
        Assert.Equal(3, summary.GetProperty("surfaceVertices").GetInt32());
        Assert.Equal(new double[] { 6, 20, 30 }, Coordinates(summary, "min"));
        Assert.Equal(new double[] { 10, 20d + (float)2.1, 35 }, Coordinates(summary, "max"));
    }

    [Theory]
    [InlineData(0, false, 4)]
    [InlineData(0, true, 4)]
    [InlineData(29, false, 4)]
    [InlineData(30, false, 5)]
    [InlineData(90, true, 5)]
    [InlineData(160, false, 5)]
    public void EmitsFreeEdgesAndOnlySharpSharedEdges(int degrees, bool reverseWinding, int expected)
    {
        double angle = degrees * Math.PI / 180;
        int[] second = reverseWinding ? [0, 1, 3] : [1, 0, 3];
        var mesh = new OsdMesh([[0, 0, 0], [1, 0, 0], [0, 1, 0], [0, -Math.Cos(angle), Math.Sin(angle)]],
            [[0, 1, 2], second]);

        byte[] image = OsdMeshWriter.Encode(mesh, Identity, "The CAM", Rgb, default);
        var lines = new OsdLines();
        bool metadataOnly = MachineTools.IsMetadataOnly(image, lines);
        using var result = JsonDocument.Parse(lines.Report(metadataOnly));
        Assert.Equal(expected, result.RootElement.GetProperty("segments").GetInt32());
        Assert.Equal(0, result.RootElement.GetProperty("coincident").GetInt32());
    }

    [Fact]
    public void RejectsInvalidGeometry()
    {
        double[][] vertices = [[0, 0, 0], [1, 0, 0], [0, 1, 0]];
        CheckFailure("OSD_MESH_EMPTY", new OsdMesh(vertices, []));
        CheckFailure("OSD_MESH_LIMIT", new OsdMesh(vertices, new int[OsdMesh.Limit + 1][]));
        CheckFailure("OSD_MESH_LIMIT", new OsdMesh(new double[3 * OsdMesh.Limit + 1][], [[0, 1, 2]]));
        CheckFailure("OSD_TRIANGLE_INDEX", new OsdMesh(vertices, [[0, 1, -1]]));
        CheckFailure("OSD_TRIANGLE_INDEX", new OsdMesh(vertices, [[0, 1, 3]]));
        CheckFailure("OSD_TRIANGLE_INDEX", new OsdMesh(vertices, [[0, 1, 2, 0]]));
        CheckFailure("OSD_TRIANGLE_DEGENERATE", new OsdMesh(vertices, [[0, 1, 1]]));
        CheckFailure("OSD_TRIANGLE_DEGENERATE", new OsdMesh([[0, 0, 0], [1, 0, 0], [2, 0, 0]], [[0, 1, 2]]));
        CheckFailure("OSD_VERTEX", new OsdMesh([[0, 0, 0], [1, 0, 0], [0, double.NaN, 0]], [[0, 1, 2]]));
        CheckFailure("OSD_MESH_PRECISION", new OsdMesh([[0, 0, 0], [1000000.01, 0, 0], [0, 1, 0]], [[0, 1, 2]]));
        CheckFailure("OSD_MESH_PRECISION", new OsdMesh([[0, 0, 0], [1, 0, 0], [1, 1e-50, 0]], [[0, 1, 2]]));
    }

    [Fact]
    public void RejectsInvalidMetadataAndSupportsCancellation()
    {
        var mesh = new OsdMesh([[0, 0, 0], [2, 0, 0], [0, 1, 0]], [[0, 1, 2]]);
        double[] projective = [.. Identity];
        projective[14] = 0.5;
        double[] overflow = [.. Identity];
        overflow[0] = double.MaxValue;
        CheckFailure("OSD_MATRIX", mesh, projective);
        CheckFailure("OSD_MATRIX", mesh, overflow);
        CheckFailure("OSD_SIGNATURE", mesh, signature: "sprutcam");
        CheckFailure("OSD_COLOR", mesh, color: [0, -0.1, 1]);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            OsdMeshWriter.Encode(mesh, Identity, "SprutCAM", Rgb, cancelled.Token));
    }

    private static double[] Coordinates(JsonElement element, string property) =>
        element.GetProperty(property).EnumerateArray().Select(value => value.GetDouble()).ToArray();

    private static void CheckFailure(string code, OsdMesh mesh, double[]? matrix = null,
        string signature = "SprutCAM", double[]? color = null) =>
        Assert.StartsWith(code + ":", Assert.Throws<McpException>(() =>
            OsdMeshWriter.Encode(mesh, matrix ?? Identity, signature, color ?? Rgb, default)).Message);
}
