using System.Text;
using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class StepStreamingTests
{
    [Theory]
    [InlineData(300001, false)]
    [InlineData(3, true)]
    public void KernelStreamsLargeOrLateColoredMeshesIntoOsd(int count, bool colored)
    {
        using var buffer = new MemoryStream(96 * count + 256);
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        byte[] palette = JsonSerializer.SerializeToUtf8Bytes(new {
            colors = colored ? new Dictionary<ulong, float[]> { [1] = [1,0,0] } : [],
            materials = Array.Empty<object>()
        });
        writer.Write(palette.Length);
        writer.Write(palette);
        for (int i = 0; i < count; i++)
        {
            writer.Write((ulong)i); writer.Write(10UL); writer.Write(20UL);
            writer.Write(0d); writer.Write(0d); writer.Write(0d);
            writer.Write(1d); writer.Write(0d); writer.Write(0d);
            writer.Write(0d); writer.Write(1d); writer.Write(0d);
        }
        buffer.Position = 0;
        using var input = new BinaryReader(buffer);
        var style = new StepStyles.Model(StepStyles.Read(input), count);
        var bytes = StepFacetImage.EncodeKernel(input, count, style);
        Assert.Equal(buffer.Length, buffer.Position);
        var mesh = OsdExchange.Read(bytes.AsSpan(), default, out _);
        Assert.Equal(3 * count, mesh.surfaceVertices);
        Assert.Equal(240 + 52 * count + (colored ? 39 : 0), bytes.Count);
        Assert.Equal(colored ? 1 : 0, style.Finish()?.ColoredTriangles ?? 0);
    }

    [Fact]
    public void ScopedMappedItemColorWritesRgbToOsdAndKeepsTransparency()
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        byte[] palette = Encoding.UTF8.GetBytes("""
            {"colors":{"12":[0,1,0]},"materials":[],
             "occurrences":{"31":{"31":{"color":[1,0,0],"transparency":0.25}}}}
            """);
        writer.Write(palette.Length);
        writer.Write(palette);
        writer.Write(11UL); writer.Write(12UL); writer.Write(13UL);
        writer.Write(0d); writer.Write(0d); writer.Write(0d);
        writer.Write(1d); writer.Write(0d); writer.Write(0d);
        writer.Write(0d); writer.Write(1d); writer.Write(0d);
        buffer.Position = 0;
        using var reader = new BinaryReader(buffer);
        var styles = new StepStyles.Model(StepStyles.Read(reader), 1, [31]);
        var osd = StepFacetImage.EncodeKernel(reader, 1, styles);
        var summary = OsdExchange.Read(osd.AsSpan(), default, out int matrix);
        Assert.Equal(3, summary.surfaceVertices);
        int begin = MachineTools.NextRecord(osd.AsSpan(), matrix);
        int color = MachineTools.NextRecord(osd.AsSpan(), begin);
        var rgb = osd.AsSpan()[color..];
        Assert.Equal((byte)4, rgb[0]);
        Assert.Equal(1f, System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(rgb[1..]));
        Assert.Equal(0f, System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(rgb[5..]));
        Assert.Equal(0f, System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(rgb[9..]));
        Assert.Equal(new System.Numerics.Vector3(1, 0, 0), Assert.Single(styles.Colors!));
        Assert.Equal(new StepTransparency(0.25, 0, 1), Assert.Single(styles.Finish()!.Transparency!));
    }

    [Fact]
    public void ManifestRetainsMoreThan256Occurrences()
    {
        if (!OperatingSystem.IsWindows()) return;
        var job = Directory.CreateTempSubdirectory("StepMany-");
        try
        {
            File.WriteAllText(Path.Combine(job.FullName,"pair.step"), "source");
            var directory = job.CreateSubdirectory("export");
            var items = Enumerable.Range(1, 513).Select(i => {
                string name = i.ToString("x32") + ".OSD";
                File.WriteAllBytes(Path.Combine(directory.FullName, name), [(byte)i]);
                return new { Name = i.ToString(), Model = name, Items = Array.Empty<object>() };
            }).ToArray();
            File.WriteAllBytes(Path.Combine(directory.FullName, "pair.step.JSON"),
                JsonSerializer.SerializeToUtf8Bytes(new {Name="Root", Model=(string?)null, Items=items}));
            var manifest = StepWorker.BuildManifest(job.FullName, "builtin", "", true);
            var parsed = AssemblyTools.CheckStepManifest(manifest, true);
            Assert.Equal(513, parsed.Images.Count);
            Assert.Equal(514, parsed.Nodes);
        }
        finally { job.Delete(true); }
    }
}
