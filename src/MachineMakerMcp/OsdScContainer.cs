using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class OsdScContainer
{
    private const int JsonLimit = 64 * 1024;
    private const int CacheLimit = 2 * 1024 * 1024;
    private const int ArchiveLimit = 12 * 1024 * 1024;
    private const int VertexLimit = 3 * OsdMesh.Limit;
    private const int BlobHeaderSize = 8 + 2 * sizeof(ulong);
    private const int BlobLimit = BlobHeaderSize + 3 * VertexLimit * sizeof(double) + 3 * OsdMesh.Limit * sizeof(uint);

    internal static byte[] Encode(OsdMesh mesh, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int vertices = mesh.Vertices.Length, triangles = mesh.Triangles.Length;
        ValidateCounts(vertices, triangles);
        using var buffer = new MemoryStream(BlobHeaderSize + 3 * vertices * sizeof(double) + 3 * triangles * sizeof(uint));
        using var writer = new BinaryWriter(buffer);
        writer.Write("SCMESH01"u8);
        writer.Write(3UL * (ulong)vertices);
        writer.Write(3UL * (ulong)triangles);
        foreach (double[] point in mesh.Vertices)
        {
            token.ThrowIfCancellationRequested();
            if (point is not { Length: 3 }) throw Invalid();
            foreach (double coordinate in point)
            {
                if (!double.IsFinite(coordinate)) throw Invalid();
                writer.Write(coordinate);
            }
        }
        foreach (int[] triangle in mesh.Triangles)
        {
            token.ThrowIfCancellationRequested();
            if (triangle is not { Length: 3 }) throw Invalid();
            foreach (int index in triangle)
            {
                if ((uint)index >= (uint)vertices) throw Invalid();
                writer.Write((uint)index);
            }
        }

        ReadOnlySpan<byte> blob = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
        string blobName = BlobName(blob);
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, "container.json", """{"format":"solidcraft-container/1"}"""u8);
            WriteEntry(archive, "document.json", JsonSerializer.SerializeToUtf8Bytes(new
            {
                format = "solidcraft/91", units = "mm", name = "component",
                next_id = 2, next_component_color_index = 0, @params = Array.Empty<object>(),
                features = new[]
                {
                    new
                    {
                        id = 1, type = "mesh_import", name = "OSD1", file = "source.osd",
                        suppressed = false, body_names = new[] { "source" },
                        meshes = new[]
                        {
                            new
                            {
                                mesh_blob = blobName, name = "source",
                                positions = Array.Empty<double>(), triangles = Array.Empty<int>()
                            }
                        }
                    }
                }
            }));
            WriteEntry(archive, blobName, blob);
        }
        token.ThrowIfCancellationRequested();
        return output.ToArray();
    }

    internal static OsdMesh Decode(byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length > ArchiveLimit) throw new McpException("SC_MESH_LIMIT");
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            if (archive.Entries.Count > 7) throw new McpException("SC_MESH_LIMIT");
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (var entry in archive.Entries)
                if (!entries.TryAdd(entry.FullName, entry)) throw Invalid();

            using var container = JsonDocument.Parse(ReadEntry(entries, "container.json", JsonLimit, token));
            Fields(container.RootElement, "format");
            if (String(container.RootElement, "format") != "solidcraft-container/1") throw Invalid();

            using var document = JsonDocument.Parse(ReadEntry(entries, "document.json", JsonLimit, token));
            string blobName = DocumentBlobName(document.RootElement);
            long cacheBytes = 0;
            foreach (var (name, entry) in entries)
            {
                if (name == blobName || name is "document.json" or "container.json") continue;
                if (name is not ("cache/model.json" or "cache/bodies.bin" or "cache/thumbnail.json" or "cache/thumbnail.png"))
                    throw Invalid();
                if (entry.Length > CacheLimit - cacheBytes) throw new McpException("SC_MESH_LIMIT");
                cacheBytes += entry.Length;
            }
            byte[] blob = ReadEntry(entries, blobName, BlobLimit, token);
            if (BlobName(blob) != blobName) throw new McpException("SC_MESH_HASH");
            return ReadBlob(blob, token);
        }
        catch (Exception exception) when (exception is IOException || exception is InvalidDataException ||
                                          exception is JsonException or NotSupportedException)
        {
            throw Invalid();
        }
    }

    private static string DocumentBlobName(JsonElement document)
    {
        Fields(document, "format", "units", "name", "next_id", "next_component_color_index", "params",
            "features", "appearances");
        if (String(document, "format") != "solidcraft/91" || String(document, "units") != "mm") throw Invalid();
        if (document.TryGetProperty("params", out _)) RequireArray(document, "params", 0);
        if (document.TryGetProperty("name", out _)) String(document, "name");
        if (document.TryGetProperty("next_component_color_index", out _))
            Integer(document, "next_component_color_index", 0);

        JsonElement feature = RequireArray(document, "features", 1)[0];
        Fields(feature, "id", "type", "name", "file", "suppressed", "body_names", "meshes");
        if (String(feature, "type") != "mesh_import" ||
            !feature.TryGetProperty("suppressed", out var suppressed) || suppressed.ValueKind != JsonValueKind.False)
            throw Invalid();
        int id = Integer(feature, "id", 1);
        if (document.TryGetProperty("next_id", out _) && Integer(document, "next_id", 2) <= id) throw Invalid();
        if (feature.TryGetProperty("name", out _)) String(feature, "name");
        if (feature.TryGetProperty("file", out _)) String(feature, "file");

        JsonElement mesh = RequireArray(feature, "meshes", 1)[0];
        Fields(mesh, "mesh_blob", "name", "positions", "triangles");
        RequireArray(mesh, "positions", 0);
        RequireArray(mesh, "triangles", 0);
        string body = String(mesh, "name");
        JsonElement bodyName = RequireArray(feature, "body_names", 1)[0];
        if (string.IsNullOrEmpty(body) || bodyName.ValueKind != JsonValueKind.String || bodyName.GetString() != body)
            throw Invalid();
        if (document.TryGetProperty("appearances", out var appearances))
            ValidateAppearance(appearances, body);

        string blob = String(mesh, "mesh_blob");
        if (blob.Length != 75 || !blob.StartsWith("blobs/", StringComparison.Ordinal) ||
            !blob.EndsWith(".mesh", StringComparison.Ordinal))
            throw Invalid();
        foreach (char character in blob.AsSpan(6, 64))
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) throw Invalid();
        return blob;
    }

    private static void ValidateAppearance(JsonElement appearances, string body)
    {
        Fields(appearances, "bodies");
        if (!appearances.TryGetProperty("bodies", out var bodies)) throw Invalid();
        Fields(bodies, body);
        if (!bodies.TryGetProperty(body, out var appearance)) return;
        Fields(appearance, "name", "color", "opacity");
        if (appearance.TryGetProperty("name", out _)) String(appearance, "name");
        if (appearance.TryGetProperty("color", out _))
            foreach (JsonElement channel in RequireArray(appearance, "color", 3).EnumerateArray())
                if (channel.ValueKind != JsonValueKind.Number || !channel.TryGetInt32(out int value) || value is < 0 or > 255)
                    throw Invalid();
        if (appearance.TryGetProperty("opacity", out var opacity) &&
            (opacity.ValueKind != JsonValueKind.Number || !opacity.TryGetDouble(out double alpha) ||
             !double.IsFinite(alpha) || alpha is < 0 or > 1))
            throw Invalid();
    }

    private static void Fields(JsonElement element, params string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name)) throw Invalid();
    }

    private static string String(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw Invalid();

    private static JsonElement RequireArray(JsonElement element, string property, int length) =>
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == length ? value : throw Invalid();

    private static int Integer(JsonElement element, string property, int minimum) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int number) && number >= minimum ? number : throw Invalid();

    private static byte[] ReadEntry(Dictionary<string, ZipArchiveEntry> entries, string name, int maximum,
        CancellationToken token)
    {
        if (!entries.TryGetValue(name, out var entry)) throw Invalid();
        if (entry.Length < 0 || entry.Length > maximum) throw new McpException("SC_MESH_LIMIT");
        using var input = entry.Open();
        var result = new byte[(int)entry.Length];
        for (int offset = 0; offset < result.Length;)
        {
            token.ThrowIfCancellationRequested();
            int read = input.Read(result.AsSpan(offset, Math.Min(64 * 1024, result.Length - offset)));
            if (read == 0) throw Invalid();
            offset += read;
        }
        if (input.ReadByte() != -1) throw Invalid();
        return result;
    }

    private static OsdMesh ReadBlob(ReadOnlySpan<byte> blob, CancellationToken token)
    {
        if (blob.Length < BlobHeaderSize || !blob.StartsWith("SCMESH01"u8)) throw Invalid();
        ulong coordinates = BinaryPrimitives.ReadUInt64LittleEndian(blob[8..]);
        ulong indices = BinaryPrimitives.ReadUInt64LittleEndian(blob[16..]);
        if (coordinates > 3UL * VertexLimit || indices > 3UL * OsdMesh.Limit) throw new McpException("SC_MESH_LIMIT");
        if (coordinates % 3 != 0 || indices % 3 != 0 ||
            (ulong)(blob.Length - BlobHeaderSize) != coordinates * sizeof(double) + indices * sizeof(uint))
            throw Invalid();
        var vertices = new double[(int)(coordinates / 3)][];
        var triangles = new int[(int)(indices / 3)][];
        ValidateCounts(vertices.Length, triangles.Length);
        int offset = BlobHeaderSize;
        for (int vertex = 0; vertex < vertices.Length; vertex++)
        {
            token.ThrowIfCancellationRequested();
            var point = new double[3];
            for (int axis = 0; axis < point.Length; axis++, offset += sizeof(double))
            {
                point[axis] = BinaryPrimitives.ReadDoubleLittleEndian(blob[offset..]);
                if (!double.IsFinite(point[axis])) throw Invalid();
            }
            vertices[vertex] = point;
        }
        for (int face = 0; face < triangles.Length; face++)
        {
            token.ThrowIfCancellationRequested();
            var triangle = new int[3];
            for (int corner = 0; corner < triangle.Length; corner++, offset += sizeof(uint))
            {
                uint index = BinaryPrimitives.ReadUInt32LittleEndian(blob[offset..]);
                if (index >= (uint)vertices.Length) throw Invalid();
                triangle[corner] = (int)index;
            }
            triangles[face] = triangle;
        }
        return new OsdMesh(vertices, triangles);
    }

    private static void ValidateCounts(int vertices, int triangles)
    {
        if (vertices > VertexLimit || triangles > OsdMesh.Limit) throw new McpException("SC_MESH_LIMIT");
        if (vertices == 0 || triangles == 0) throw Invalid();
    }

    private static string BlobName(ReadOnlySpan<byte> blob) =>
        $"blobs/{Convert.ToHexStringLower(SHA256.HashData(blob))}.mesh";

    private static void WriteEntry(ZipArchive archive, string name, ReadOnlySpan<byte> bytes)
    {
        using var stream = archive.CreateEntry(name).Open();
        stream.Write(bytes);
    }

    private static McpException Invalid() => new("SC_MESH_INVALID");
}
