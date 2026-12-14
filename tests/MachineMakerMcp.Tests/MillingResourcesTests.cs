using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace MachineMakerMcp.Tests;

public class MillingResourcesTests
{
    // Minimal format 22 fixture with class 49 only. All payloads are synthetic.
    static byte[] Fixture(params string[] names)
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        buffer.Position = 48;
        w.Write("2022.3.62f3\0"u8);
        w.Write(19);
        w.Write(false);
        w.Write(1);
        w.Write(49);
        w.Write(new byte[19]);
        w.Write(names.Length);
        while (buffer.Position % 4 != 0) w.Write((byte)0);
        long table = buffer.Position;
        long start = table + 24 * names.Length;
        buffer.Position = start;
        for (int i = 0; i < names.Length; ++i)
        {
            while (buffer.Position % 4 != 0) w.Write((byte)0);
            long offset = buffer.Position;
            w.Write(names[i].Length);
            w.Write(Encoding.ASCII.GetBytes(names[i]));
            while (buffer.Position % 4 != 0) w.Write((byte)0);
            w.Write(6);
            w.Write("sample"u8);
            long end = buffer.Position;
            buffer.Position = table + 24 * i;
            w.Write((long)i + 1);
            w.Write(offset - start);
            w.Write((int)(end - offset));
            w.Write(0);
            buffer.Position = end;
        }
        var data = buffer.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(8), 22);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(20), (int)start - 48);
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(24), data.Length);
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(32), start);
        return data;
    }

    [Fact]
    public void ReportsMissingDuplicateAndUnexpectedHashesWithoutExposingContents()
    {
        var input = Fixture("Other", "MillingMachineExtensions");
        var report = MillingResources.Scan(input, out var unavailable);
        Assert.Null(unavailable);
        Assert.Equal("missing", report.Geometry.Status);
        Assert.Equal("hash_mismatch", report.Extensions.Status);
        Assert.False(report.ResourcesVerified);
        Assert.DoesNotContain("sample", JsonSerializer.Serialize(report));
        Assert.Throws<InvalidDataException>(() => MillingResources.Parse(input));
        var duplicate = Fixture(MillingResources.Template, MillingResources.Template);
        var other = MillingResources.Scan(duplicate, out _);
        Assert.Equal("duplicate", other.Geometry.Status);
        Assert.Null(other.Geometry.Sha256);
        Assert.Equal("missing", other.Extensions.Status);
        Assert.Throws<InvalidDataException>(() => MillingResources.Parse(duplicate));
    }

    [Fact]
    public void MissingFileIsDistinctFromMissingTemplate()
    {
        var report = MillingResources.Inspect(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        Assert.Equal("missing_file", report.FileStatus);
        Assert.Equal("not_checked", report.Geometry.Status);
        Assert.Equal("not_checked", report.Extensions.Status);
        Assert.False(report.ResourcesVerified);
    }

    [Fact]
    public void RejectsUnsupportedOrTruncatedFiles()
    {
        foreach (int length in new[] { 0, 48, 63, 128 })
            Assert.Throws<InvalidDataException>(() => MillingResources.Parse(new byte[length]));

        var fake = new byte[128];
        BinaryPrimitives.WriteInt32BigEndian(fake.AsSpan(8), 22);
        BinaryPrimitives.WriteInt32BigEndian(fake.AsSpan(20), 32);
        BinaryPrimitives.WriteInt64BigEndian(fake.AsSpan(24), fake.Length);
        BinaryPrimitives.WriteInt64BigEndian(fake.AsSpan(32), 80);
        fake[48] = 65;
        BinaryPrimitives.WriteInt32LittleEndian(fake.AsSpan(50), 19);
        BinaryPrimitives.WriteInt32LittleEndian(fake.AsSpan(55), int.MaxValue);
        Assert.Throws<InvalidDataException>(() => MillingResources.Parse(fake));
    }

    [Fact]
    public void ReadsInstalledResourcesAndRejectsChangedContent()
    {
        var home = Environment.GetEnvironmentVariable("MM19_HOME");
        if (string.IsNullOrEmpty(home)) return;
        var resources = MillingResources.Load(home);
        var report = MillingResources.Inspect(home);
        Assert.True(report.ResourcesVerified);
        Assert.Equal("verified", report.Geometry.Status);
        Assert.Equal("verified", report.Extensions.Status);
        using var geometry = JsonDocument.Parse(resources.Geometry);
        Assert.Equal(MillingResources.Template, geometry.RootElement.GetProperty("id").GetString());
        Assert.Contains(MillingResources.Template, resources.Extensions);
        var bytes = File.ReadAllBytes(Path.Combine(home, "MachineMaker_Data", "resources.assets"));
        int name = bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(MillingResources.Template));
        Assert.True(name >= 0);
        var modified = (byte[])bytes.Clone();
        while (name >= 0)
        {
            modified[name] = (byte)'_';
            var scan = MillingResources.Scan(modified, out _);
            if (scan.Geometry.Status == "missing") break;
            modified[name] = bytes[name];
            var next = modified.AsSpan(name + 1).IndexOf(Encoding.ASCII.GetBytes(MillingResources.Template));
            name = next < 0 ? -1 : name + 1 + next;
        }
        var missing = MillingResources.Scan(modified, out _);
        Assert.Equal("missing", missing.Geometry.Status);
        Assert.Equal("verified", missing.Extensions.Status);
        Assert.Throws<InvalidDataException>(() => MillingResources.Parse(modified));
        foreach (var text in new[] { resources.Geometry, resources.Extensions })
        {
            var content = Encoding.UTF8.GetBytes(text);
            int index = bytes.AsSpan().IndexOf(content);
            Assert.True(index >= 0);
            bytes[index] ^= 1;
            Assert.Throws<InvalidDataException>(() => MillingResources.Parse(bytes));
            bytes[index] ^= 1;
        }
        Assert.Equal(resources, MillingResources.Parse(bytes));
    }
}
