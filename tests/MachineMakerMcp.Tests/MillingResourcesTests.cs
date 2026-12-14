using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace MachineMakerMcp.Tests;

public class MillingResourcesTests
{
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
        using var geometry = JsonDocument.Parse(resources.Geometry);
        Assert.Equal(MillingResources.Template, geometry.RootElement.GetProperty("id").GetString());
        Assert.Contains(MillingResources.Template, resources.Extensions);
        var bytes = File.ReadAllBytes(Path.Combine(home, "MachineMaker_Data", "resources.assets"));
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
