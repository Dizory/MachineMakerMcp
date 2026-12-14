using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MachineMakerMcp.Tests;

public class OsdExchangeTests
{
    const int PayloadOffset = 299;
    static readonly double[] Identity =
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1
    ];
    static readonly double[] Placement =
    [
        0, -1, 0, 10,
        1, 0, 0, 20,
        0, 0, 1, 30,
        0, 0, 0, 1
    ];

    [Theory]
    [InlineData("+SprutCAM", "+ The CAM", 4)]
    [InlineData("+ The CAM", "+SprutCAM", 5)]
    [InlineData("+SprutCAM", "+ The CAM", 6)]
    public void ComparesPlacedAndBakedSurfaceWithoutReapplyingMatrix(string firstHeader, string secondHeader, int mode)
    {
        byte[] mesh = Primitive(mode, (0, 0, 0), (2, 0, 0), (0, 4, 5));
        byte[] placed = Osd(firstHeader, Placement, mesh);
        byte[] bakedMesh = Primitive(mode, (10, 20, 30), (10, 22, 30), (6, 20, 35));
        byte[] baked = Osd(secondHeader, Identity, bakedMesh);

        JsonElement comparison = Compare(placed, baked);
        Assert.Equal("mm.osd-exchange/1", comparison.GetProperty("schema").GetString());
        Flag(comparison, "sameBytes", false);
        Flag(comparison, "samePayload", false);
        Flag(comparison, "sameMatrix", false);
        Flag(comparison, "boundsMatch", true);
        Flag(comparison, "snapCountChanged", false);
        Flag(comparison, "topologyChecked", false);
        Assert.Equal(0d, comparison.GetProperty("maxBoundsDelta").GetDouble());

        JsonElement before = comparison.GetProperty("before");
        JsonElement after = comparison.GetProperty("after");
        CheckSide(before, placed, Placement, 0);
        CheckSide(after, baked, Identity, 0);
        Assert.Equal(new double[] { 6, 20, 30 }, Array(before, "min"));
        Assert.Equal(new double[] { 10, 22, 35 }, Array(before, "max"));
        Assert.Equal(Array(before, "min"), Array(after, "min"));
        Assert.Equal(Array(before, "max"), Array(after, "max"));

        JsonElement doubled = Compare(placed, Osd(secondHeader, Placement, bakedMesh));
        Flag(doubled, "sameMatrix", true);
        Flag(doubled, "boundsMatch", false);
        Assert.Equal(30d, doubled.GetProperty("maxBoundsDelta").GetDouble());
    }

    [Theory]
    [InlineData(0.0009, true)]
    [InlineData(0.0011, false)]
    public void UsesAbsoluteBoundsToleranceWithoutTreatingMatricesAsEqual(double shift, bool match)
    {
        byte[] mesh = Primitive(4, (0, 0, 0), (2, 0, 0), (0, 4, 5));
        double[] moved = [.. Identity];
        moved[3] = shift;
        JsonElement comparison = Compare(Osd("+SprutCAM", Identity, mesh), Osd("+SprutCAM", moved, mesh));
        Flag(comparison, "sameBytes", false);
        Flag(comparison, "samePayload", true);
        Flag(comparison, "sameMatrix", false);
        Flag(comparison, "boundsMatch", match);
        Assert.Equal(shift, comparison.GetProperty("maxBoundsDelta").GetDouble(), 12);
    }

    [Fact]
    public void PreservesMetadataOnlyAxisAndReportsNoSurfaceBounds()
    {
        byte[] empty = Osd("+ The CAM", Identity, [5, 0]);
        JsonElement same = Compare(empty, empty);
        Flag(same, "sameBytes", true);
        Flag(same, "samePayload", true);
        Flag(same, "sameMatrix", true);
        Flag(same, "emptyPreserved", true);
        Assert.Equal(JsonValueKind.Null, same.GetProperty("boundsMatch").ValueKind);
        Assert.Equal(JsonValueKind.Null, same.GetProperty("maxBoundsDelta").ValueKind);
        foreach (string key in new[] { "before", "after" })
        {
            JsonElement side = same.GetProperty(key);
            Flag(side, "metadataOnly", true);
            Assert.Equal(0, side.GetProperty("surfaceVertices").GetInt32());
            Assert.Equal(JsonValueKind.Null, side.GetProperty("min").ValueKind);
            Assert.Equal(JsonValueKind.Null, side.GetProperty("max").ValueKind);
        }

        byte[] lines = Osd("+ The CAM", Identity, Primitive(1, (0, 0, 0), (1, 2, 3)));
        JsonElement changed = Compare(empty, lines);
        Flag(changed, "emptyPreserved", false);
        Flag(changed.GetProperty("after"), "metadataOnly", false);
        Assert.Equal(JsonValueKind.Null, changed.GetProperty("boundsMatch").ValueKind);
        Assert.Equal(JsonValueKind.Null, changed.GetProperty("maxBoundsDelta").ValueKind);
    }

    [Fact]
    public void ReportsChangedSnapsWithoutIncludingThemInSurfaceBounds()
    {
        byte[] mesh = Primitive(4, (0, 0, 0), (2, 0, 0), (0, 4, 5));
        byte[] snap = new byte[73];
        snap[0] = 9;
        BinaryPrimitives.WriteDoubleLittleEndian(snap.AsSpan(1), 1000);
        byte[] before = Osd("+SprutCAM", Identity, mesh);
        byte[] after = Osd("+SprutCAM", Identity, [.. mesh, .. snap]);
        JsonElement comparison = Compare(before, after);
        Flag(comparison, "samePayload", false);
        Flag(comparison, "snapCountChanged", true);
        Flag(comparison, "boundsMatch", true);
        CheckSide(comparison.GetProperty("before"), before, Identity, 0);
        CheckSide(comparison.GetProperty("after"), after, Identity, 1);
        Assert.Equal(new double[] { 2, 4, 5 }, Array(comparison.GetProperty("after"), "max"));
    }

    [Fact]
    public void RejectsRepeatedMatrixAndTruncatedRecords()
    {
        byte[] mesh = Primitive(4, (0, 0, 0), (2, 0, 0), (0, 4, 5));
        byte[] valid = Osd("+SprutCAM", Identity, mesh);
        byte[] repeated = [.. valid, .. valid[170..PayloadOffset]];
        Assert.Throws<InvalidDataException>(() => OsdExchange.Compare(valid, repeated, default));
        Assert.Throws<InvalidDataException>(() => OsdExchange.Compare(valid[..(PayloadOffset - 1)], valid, default));
        Assert.Throws<InvalidDataException>(() => OsdExchange.Compare(valid, valid[..^2], default));
    }

    [Fact]
    public void ComparesOurCompactStepStreamWithPluginBoxAndOpaquePadding()
    {
        byte[] full = Osd("+SprutCAM", Identity, Primitive(4, (0, 0, 0), (2, 0, 0), (0, 4, 5)));
        full.AsSpan(154, 16).Fill(0xff);
        byte[] compact = [.. full[..105], .. full[170..]];
        compact.AsSpan(0, 101).Clear();
        ReadOnlySpan<byte> title = "OpenGL stream file (version 2.00)"u8;
        compact[0] = (byte)title.Length;
        title.CopyTo(compact.AsSpan(1));
        var result = Compare(compact, full);
        Flag(result, "samePayload", true);
        Flag(result, "sameMatrix", true);
        Flag(result, "boundsMatch", true);
    }

    static byte[] Point(double x, double y, double z, double nx, double ny, double nz)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write((byte)8);
        foreach (var value in new[] {x,y,z,nx,ny,nz}) writer.Write(value);
        return buffer.ToArray();
    }

    [Fact]
    public void SamePlacedSnapsAcrossDifferentMatricesPreserveOrderAndNormalSign()
    {
        byte[] mesh = Primitive(4, (0,0,0), (1,0,0), (0,1,0));
        byte[] a = Point(1,2,3,1,0,0), b = Point(1,3,4,0,1,0);
        byte[] c = Point(8,21,33,-0d,1,0), d = Point(7,21,34,-1,0,0);
        byte[] before = Osd("+SprutCAM", Placement, [..mesh, ..a, ..b, ..a]);
        var same = Compare(before, Osd("+ The CAM", Identity, [..mesh, ..c, ..d, ..c]));
        Flag(same, "sameRawSnaps", false);
        Flag(same, "sameOrderedPlacedSnaps", true);
        Assert.Equal(3, same.GetProperty("beforeSnaps").GetProperty("points").GetInt32());
        var reordered = Compare(before, Osd("+ The CAM", Identity, [..mesh, ..d, ..c, ..c]));
        Flag(reordered, "sameOrderedPlacedSnaps", false);
        Flag(reordered, "snapCountChanged", false);
        var flipped = Compare(before, Osd("+ The CAM", Identity, [..mesh, ..c, ..d, ..Point(8,21,33,0,-1,0)]));
        Flag(flipped, "sameOrderedPlacedSnaps", false);
    }

    [Fact]
    public void UnavailableSnapPlacementDoesNotHideLocalComparison()
    {
        byte[] mesh = Primitive(4, (0,0,0), (1,0,0), (0,1,0));
        byte[] plain = Osd("+SprutCAM", Identity, mesh);
        var empty = Compare(plain, plain);
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("sameOrderedPlacedSnaps").ValueKind);
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("sameRawSnaps").ValueKind);
        double[] scaled = [..Identity], overflow = [..Identity];
        scaled[0] = 2;
        overflow[3] = double.MaxValue;
        foreach (double[] matrix in new[] {scaled, overflow})
        {
            byte[] data = Osd("+SprutCAM", matrix, [..mesh, ..Point(double.MaxValue,2,3,1,0,0)]);
            var result = Compare(data, data);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("sameOrderedPlacedSnaps").ValueKind);
            Flag(result, "sameRawSnaps", true);
            Flag(Compare(plain, data), "sameOrderedPlacedSnaps", false);
        }
    }

    static JsonElement Compare(byte[] before, byte[] after)
    {
        using JsonDocument document = JsonDocument.Parse(OsdExchange.Compare(before, after, default));
        return document.RootElement.Clone();
    }

    static void CheckSide(JsonElement side, byte[] bytes, double[] matrix, int snaps)
    {
        static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        Assert.Equal(Hash(bytes), side.GetProperty("sha256").GetString());
        Assert.Equal(Hash(bytes.AsSpan(PayloadOffset)), side.GetProperty("payloadSha256").GetString());
        Assert.Equal(matrix, Array(side, "matrixRowMajor"));
        Flag(side, "metadataOnly", false);
        Assert.Equal(3, side.GetProperty("surfaceVertices").GetInt32());
        Assert.Equal(snaps, side.GetProperty("snapCount").GetInt32());
    }

    static void Flag(JsonElement element, string property, bool value) =>
        Assert.Equal(value, element.GetProperty(property).GetBoolean());

    static double[] Array(JsonElement element, string property) =>
        element.GetProperty(property).EnumerateArray().Select(value => value.GetDouble()).ToArray();

    static byte[] Osd(string prefix, double[] rowMajor, byte[] payload)
    {
        byte[] bytes = new byte[PayloadOffset + payload.Length];
        byte[] title = Encoding.ASCII.GetBytes($"{prefix}: OpenGL stream file (version 2.00)");
        title.CopyTo(bytes, 0);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(101), 2);
        bytes[105] = 6;
        double[] box = [-1, -1, -1, 1, 8, 8, 8, 1];
        for (int i = 0; i < box.Length; i++)
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(106 + i * sizeof(double)), box[i]);
        bytes[170] = 7;
        for (int row = 0; row < 4; row++)
            for (int column = 0; column < 4; column++)
                BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(171 + (column * 4 + row) * sizeof(double)),
                    rowMajor[row * 4 + column]);
        payload.CopyTo(bytes, PayloadOffset);
        return bytes;
    }

    static byte[] Primitive(int mode, params (float X, float Y, float Z)[] points)
    {
        byte[] bytes = new byte[5 + points.Length * 13 + 1];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), mode);
        int offset = 5;
        foreach ((float x, float y, float z) in points)
        {
            bytes[offset] = 3;
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 1), x);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 5), y);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 9), z);
            offset += 13;
        }
        bytes[offset] = 1;
        return bytes;
    }
}
