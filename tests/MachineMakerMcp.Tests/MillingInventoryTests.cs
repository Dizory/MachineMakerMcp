using System.Security.Cryptography;
using System.Text.Json;
using static MachineMakerMcp.MillingInventory;

namespace MachineMakerMcp.Tests;

public sealed class MillingInventoryTests : IDisposable
{
    private const string Id = "MM_0123456789abcdef0123456789abcdef";
    private const string Xml = Id + ".xml";
    private const string Empty = "Images/X.osd";
    private const string Card = "Preview.bmp";
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-files-");

    public void Dispose() => folder.Delete(recursive: true);

    private static Entry Row(string name, byte[] bytes) =>
        new(name, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));

    private Capture Create(bool card)
    {
        folder.CreateSubdirectory("Images");
        File.WriteAllBytes(Path.Combine(folder.FullName, Xml), "<example/>"u8.ToArray());
        File.WriteAllBytes(Path.Combine(folder.FullName, Empty), new byte[236]);
        if (card) File.WriteAllBytes(Path.Combine(folder.FullName, Card), [1, 2, 3]);
        return new Capture(folder.FullName, Id, ["X"], card);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecordsSnapshotBytesInOrdinalOrderWithoutSidecar(bool card)
    {
        var collector = Create(card);
        if (card) await collector.Read(Card);
        await collector.Read(Xml);
        var data = await collector.Read(Empty);
        var inventory = collector.Finish();
        Assert.Equal("mm.milling-files/1", inventory.Schema);
        Assert.True(inventory.ValidFor(Id, 1, card));
        Assert.False(inventory.ValidFor(Id, 1, !card));
        Assert.Equal(Row(Empty, data), inventory.Files[0]);
        Assert.Equal(Row(Xml, "<example/>"u8.ToArray()), inventory.Files[1]);
        if (card) Assert.Equal(Row(Card, [1, 2, 3]), inventory.Files[2]);
        var json = JsonSerializer.SerializeToElement(inventory, JsonSerializerOptions.Web);
        Assert.Equal(["files", "schema"], json.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(["path", "sha256", "size"], json.GetProperty("files")[0].EnumerateObject()
            .Select(p => p.Name).Order().ToArray());
        Assert.Equal(inventory.Files.Length, folder.EnumerateFiles("*", SearchOption.AllDirectories).Count());
    }

    [Fact]
    public async Task RequiresExactlyThePlannedNames()
    {
        var collector = Create(false);
        foreach (var key in new[] { "../X", "X.osd", "XPart0123456789abcdef", "BasePart0123456789ABCDEF" })
            Assert.Throws<InvalidDataException>(() => new Capture(folder.FullName, Id, [key], false));
        Assert.Throws<InvalidDataException>(() => new Capture(folder.FullName, Id, ["Y", "Y"], false));
        Assert.Throws<InvalidDataException>(() => new Capture(folder.FullName, "../" + Id, ["X"], false));
        foreach (var other in new[] { Card, "Images/Y.osd", "Images/x.osd", "../" + Xml })
            await Assert.ThrowsAsync<InvalidDataException>(() => collector.Read(other));
        await collector.Read(Xml);
        await Assert.ThrowsAsync<InvalidDataException>(() => collector.Read(Xml));
        Assert.Throws<InvalidDataException>(() => collector.Finish());
        await collector.Read(Empty);
        File.WriteAllBytes(Path.Combine(folder.FullName, "unexpected.txt"), [0]);
        Assert.Throws<InvalidDataException>(() => collector.Finish());
    }

    [Fact]
    public async Task RejectsMissingOrEmptyOutput()
    {
        var collector = Create(false);
        File.WriteAllBytes(Path.Combine(folder.FullName, Empty), []);
        await Assert.ThrowsAsync<InvalidDataException>(() => collector.Read(Empty));
        File.Delete(Path.Combine(folder.FullName, Xml));
        await Assert.ThrowsAsync<InvalidDataException>(() => collector.Read(Xml));
        Assert.Throws<InvalidDataException>(() => collector.Finish());
    }

    [Fact]
    public void ValidatesEveryImageCountAndTheAggregateByteLimit()
    {
        var parts = Enumerable.Range(0, 65).Select(i => Row($"Images/ZPart{i:X16}.osd", [7])).ToArray();
        var xml = Row(Xml, [1]);
        for (int count = 0; count <= 65; count++)
        {
            var inventory = new MillingInventory(MillingInventory.Version, [.. parts[..count], xml]);
            Assert.Equal(count is >= 1 and <= 64, inventory.ValidFor(Id, count, false));
        }
        var four = parts.Take(4).Select(r => r with { Size = ImageLimit }).ToArray();
        Assert.True(new MillingInventory(MillingInventory.Version, [.. four, xml]).ValidFor(Id, 4, false));
        Assert.False(new MillingInventory(MillingInventory.Version, [.. four, parts[4], xml]).ValidFor(Id, 5, false));
        Assert.False(new MillingInventory(MillingInventory.Version, [parts[0], xml with { Size = SmallLimit + 1 }]).ValidFor(Id, 1, false));
        Assert.False(new MillingInventory(MillingInventory.Version, [parts[0], xml, Row(Card, [2]) with { Size = SmallLimit + 1 }])
            .ValidFor(Id, 1, true));
    }

    [Fact]
    public void RejectsMalformedWorkerLists()
    {
        var row = Row(Empty, [1]);
        var xml = Row(Xml, [2]);
        foreach (var invalid in new[]
        {
            row with { Path = "Images/../x.osd" }, row with { Size = ImageLimit + 1 },
            row with { Size = 0 }, row with { Sha256 = new string('A', 64) }, row with { Sha256 = "" }
        })
            Assert.False(new MillingInventory(MillingInventory.Version, [invalid, xml]).ValidFor(Id, 1, false));
        Assert.False(new MillingInventory(MillingInventory.Version, [row, row, xml]).ValidFor(Id, 2, false));
        Assert.False(new MillingInventory(MillingInventory.Version, [xml, row]).ValidFor(Id, 1, false));
        Assert.False(new MillingInventory(MillingInventory.Version, [row, xml]).ValidFor("MM_" + new string('0', 32), 1, false));
        Assert.False(new MillingInventory("wrong", [row, xml]).ValidFor(Id, 1, false));
    }
}
