using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class OsdScContainerTests
{
    [Fact]
    public void WritesThreeEntriesAndRoundTripsCoordinatesAndWinding()
    {
        OsdMesh source = ExampleMesh();
        byte[] bytes = OsdScContainer.Encode(source, default);
        using var archive = new ZipArchive(new MemoryStream(bytes));
        Assert.Equal(3, archive.Entries.Count);
        Assert.NotNull(archive.GetEntry("container.json"));
        Assert.NotNull(archive.GetEntry("document.json"));
        var entry = Assert.Single(archive.Entries, entry => entry.FullName.StartsWith("blobs/"));
        using var reader = new BinaryReader(entry.Open());
        Assert.Equal("SCMESH01", Encoding.ASCII.GetString(reader.ReadBytes(8)));
        Assert.Equal(12UL, reader.ReadUInt64());
        Assert.Equal(6UL, reader.ReadUInt64());

        OsdMesh decoded = OsdScContainer.Decode(bytes, default);
        Assert.Equal(source.Vertices.Length, decoded.Vertices.Length);
        Assert.Equal(source.Triangles.Length, decoded.Triangles.Length);
        for (int i = 0; i < source.Vertices.Length; i++) Assert.Equal(source.Vertices[i], decoded.Vertices[i]);
        for (int i = 0; i < source.Triangles.Length; i++) Assert.Equal(source.Triangles[i], decoded.Triangles[i]);
    }

    [Theory]
    [InlineData("\"units\":\"mm\"", "\"units\":\"inch\"")]
    [InlineData("\"units\":\"mm\"", "\"units\":\"mm\",\"units\":\"mm\"")]
    [InlineData("\"units\":\"mm\"", "\"units\":\"mm\",\"components\":[]")]
    [InlineData("\"type\":\"mesh_import\"", "\"type\":\"extrude\"")]
    [InlineData("\"suppressed\":false", "\"suppressed\":true")]
    [InlineData("\"suppressed\":false", "\"suppressed\":false,\"transform\":[]")]
    [InlineData("\"suppressed\":false", "\"suppressed\":false,\"children\":[]")]
    [InlineData("\"positions\":[]", "\"positions\":[0,0,0]")]
    public void RejectsUnsupportedAndAmbiguousDocuments(string before, string after)
    {
        byte[] bytes = Rewrite(archive => ReplaceDocument(archive, before, after));
        Fails(bytes, "SC_MESH_INVALID");
    }

    [Fact]
    public void IgnoresCacheContentAndRejectsDuplicateEntries()
    {
        byte[] bytes = Rewrite(archive => Write(archive, "cache/model.json", "irrelevant data"u8));
        Assert.Equal(2, OsdScContainer.Decode(bytes, default).Triangles.Length);
        Fails(Rewrite(archive => Write(archive, "document.json", "{}"u8)), "SC_MESH_INVALID");
    }

    [Fact]
    public void RejectsExcessiveUncompressedLength()
    {
        byte[] bytes = Rewrite(archive => Replace(archive, "document.json", new byte[128 * 1024]));
        Fails(bytes, "SC_MESH_LIMIT");
    }

    [Fact]
    public void RejectsBlobWhoseBytesDoNotMatchItsHash()
    {
        byte[] bytes = Rewrite(archive =>
        {
            string blob = Blob(archive).FullName;
            Replace(archive, blob, "changed"u8);
        });
        Fails(bytes, "SC_MESH_HASH");
    }

    [Theory]
    [InlineData(0, "SC_MESH_INVALID")]
    [InlineData(1, "SC_MESH_INVALID")]
    [InlineData(2, "SC_MESH_LIMIT")]
    public void RejectsInvalidBlobEvenWhenItsHashMatches(int defect, string code)
    {
        byte[] bytes = Rewrite(archive =>
        {
            ZipArchiveEntry entry = Blob(archive);
            string before = entry.FullName;
            byte[] data = Read(entry);
            switch (defect)
            {
                case 0:
                    BinaryPrimitives.WriteDoubleLittleEndian(data.AsSpan(24), double.NaN);
                    break;
                case 1:
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24 + 12 * sizeof(double)), 4);
                    break;
                case 2:
                    BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16), ulong.MaxValue);
                    break;
            }
            string after = $"blobs/{Convert.ToHexStringLower(SHA256.HashData(data))}.mesh";
            entry.Delete();
            Write(archive, after, data);
            ReplaceDocument(archive, before, after);
        });
        Fails(bytes, code);
    }

    [Fact]
    public void RejectsMalformedArchiveAndInvalidMeshOnWrite()
    {
        Fails("invalid zip"u8.ToArray(), "SC_MESH_INVALID");
        var invalid = new OsdMesh([[0, 0, 0]], [[0, 0, -1]]);
        Assert.Equal("SC_MESH_INVALID", Assert.Throws<McpException>(() => OsdScContainer.Encode(invalid, default)).Message);
    }

    private static void Fails(byte[] bytes, string code) =>
        Assert.Equal(code, Assert.Throws<McpException>(() => OsdScContainer.Decode(bytes, default)).Message);

    [Fact]
    public void StrictTransformChecksEveryOrderedCoordinateWithoutRoundingOrDroppingVertices()
    {
        double[] pose = [0,-1,0,20, 1,0,0,-30, 0,0,1,50, 0,0,0,1];
        double[] delta = [1,0,0,7, 0,0,-1,-11, 0,1,0,13, 0,0,0,1];
        byte[] source = OsdMeshWriter.Encode(ExampleMesh(), pose, "The CAM", [0.2,0.3,0.4], default);
        OsdMesh moved = new([[27,-61,-17], [27,-61,-15.75], [26,-57.5,-16], [26,-61,-17]],
            [[0,1,2], [2,3,0]]);
        var returned = OsdTools.RestoreTransformed(source, moved, delta, default, out _);
        Assert.Equal(source[..171], returned[..171]);
        Assert.Equal(source[299..], returned[299..]);
        Assert.True(OsdTools.SameSurface(OsdMesh.Decode(returned, true, default), moved, default));
        void Reject(OsdMesh modified)
        {
            var error = Assert.Throws<McpException>(() => OsdTools.RestoreTransformed(source, modified, delta, default, out _));
            Assert.Equal("OSD_TRANSFORM_MISMATCH", error.Message);
        }
        Reject(moved with { Triangles = [[2,3,0], [0,1,2]] });
        Reject(moved with { Triangles = [[0,1,2], [2,0,3]] });
        Reject(moved with { Triangles = [[0,1,2]] });
        Reject(moved with { Vertices = [..moved.Vertices, [10,20,30]] });
        moved.Vertices[3][2] = Math.BitIncrement(-17d);
        Reject(moved);
    }

    private static OsdMesh ExampleMesh() =>
        new([[0, 0, 0], [1.25, 0, 0], [1, 1, -3.5], [0, 1, 0]], [[0, 1, 2], [2, 3, 0]]);

    private static byte[] Rewrite(Action<ZipArchive> edit)
    {
        using var stream = new MemoryStream();
        stream.Write(OsdScContainer.Encode(ExampleMesh(), default));
        stream.Position = 0;
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true)) edit(archive);
        return stream.ToArray();
    }

    private static void ReplaceDocument(ZipArchive archive, string before, string after)
    {
        string document = Encoding.UTF8.GetString(Read(archive.GetEntry("document.json")!));
        Assert.Contains(before, document, StringComparison.Ordinal);
        Replace(archive, "document.json", Encoding.UTF8.GetBytes(document.Replace(before, after, StringComparison.Ordinal)));
    }

    private static ZipArchiveEntry Blob(ZipArchive archive) =>
        Assert.Single(archive.Entries, entry => entry.FullName.StartsWith("blobs/", StringComparison.Ordinal));

    private static byte[] Read(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var data = new MemoryStream();
        stream.CopyTo(data);
        return data.ToArray();
    }

    private static void Replace(ZipArchive archive, string name, ReadOnlySpan<byte> bytes)
    {
        archive.GetEntry(name)!.Delete();
        Write(archive, name, bytes);
    }

    private static void Write(ZipArchive archive, string name, ReadOnlySpan<byte> bytes)
    {
        using var stream = archive.CreateEntry(name).Open();
        stream.Write(bytes);
    }
}
