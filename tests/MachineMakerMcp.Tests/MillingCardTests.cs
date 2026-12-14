using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class MillingCardTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-card-");
    private string Manifest => Path.Combine(folder.FullName, "a.mm.json");
    private static JsonElement Plan(string name, byte[] bytes) =>
        JsonSerializer.SerializeToElement(new { image = name, sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) });

    private static byte[] Bitmap(int width, int height)
    {
        int row = 3 * width;
        while (row % 4 != 0) row++;
        var bytes = new byte[54 + row * height];
        "BM"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), bytes.Length);
        bytes[10] = 54;
        bytes[14] = 40;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), height);
        bytes[26] = 1;
        bytes[28] = 24;
        return bytes;
    }

    [Fact]
    public void ChecksPaddedRowsAndHeaderFields()
    {
        foreach (int width in new[] { 1, 2, 3, 4, 236, 2048 })
        {
            var bytes = Bitmap(width, 2);
            Assert.Equal((width, 2), MillingCard.Dimensions(bytes));
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(34), bytes.Length - 54);
            Assert.Equal((width, 2), MillingCard.Dimensions(bytes));
            foreach (int index in new[] { 0, 2, 6, 8, 10, 14, 22, 26, 28, 30, 34, 46, 50 })
            {
                var copy = bytes.ToArray();
                copy[index] ^= 1;
                Assert.Equal("CARD_BMP_INVALID", Assert.Throws<McpException>(() => MillingCard.Dimensions(copy)).Message);
            }
        }
        foreach (var invalid in new[] { new byte[53], Bitmap(0, 2), Bitmap(1, 2049), Bitmap(2049, 1) })
            Assert.Throws<McpException>(() => MillingCard.Dimensions(invalid));
    }

    private async Task Reject(JsonElement card, string code)
    {
        var error = await Assert.ThrowsAsync<McpException>(() => MillingCard.Read(Manifest, card, default));
        Assert.Equal(code, error.Message);
    }

    [Fact]
    public async Task ValidatesNamesAndHashesBeforeOpening()
    {
        foreach (var name in new[] { "", ".bmp", " a.bmp", "../a.bmp", "a\\b.bmp", "a:stream.bmp", "a.bmp.",
                 "a.bmp\n", "a.png", "LPT1.bmp", "conin$.bmp", "NUL .x.bmp", "com³.bmp", "X:foo.bmp" })
            await Reject(Plan(name, []), "CARD_PATH");
        var plan = Plan("test.bmp", []).GetRawText();
        foreach (var invalid in new[] { "{}", "null", "[]", "{\"image\":\"bad\"," + plan[1..],
                 plan.Replace("sha256", "SHA256"), plan.Replace("e3b0", "E3B0"), plan.Replace("e3b0", "e3b") })
            await Reject(JsonSerializer.Deserialize<JsonElement>(invalid), "CARD_FORMAT");
        await Reject(Plan("absent.bmp", []), "CARD_NOT_FOUND");
    }

    [Fact]
    public async Task ReadsOnlyTheReviewedBytes()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string name = "Картинка 1.BMP";
        string path = Path.Combine(folder.FullName, name);
        var original = Bitmap(3, 2);
        File.WriteAllBytes(path, original);
        var plan = Plan(name, original);
        var saved = await MillingCard.Read(Manifest, plan, default);
        Assert.Equal(original, saved.Bytes);
        File.WriteAllBytes(path, [1]);
        await Reject(plan, "CARD_DIGEST_MISMATCH");
        await Reject(Plan(name, [1]), "CARD_BMP_INVALID");
        using (var stream = File.OpenWrite(path)) stream.SetLength(4 * 1024 * 1024 + 1);
        await Reject(plan, "CARD_TOO_LARGE");
        Assert.Equal(original, saved.Bytes);
    }

    public void Dispose() => folder.Delete(true);
}
