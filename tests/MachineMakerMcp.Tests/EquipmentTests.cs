using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class EquipmentTests
{
    // Independent of the installed schemas. Two opposite Y rotations put the scaled Z motion on X.
    private static Equipment Fixture() => new("selector", "module", "empty",
        new("table", "Part", "X", EquipmentTools.Shift(0, 0, 23)),
        new("face", "Part", "Tilt", [0,0,1,0, 0,1,0,0, -1,0,0,0, 0,0,0,1]),
        EquipmentTools.Shift(12, -5, 0), EquipmentTools.Shift(4, -6, 9),
        [0,0,-1,0, 0,1,0,0, 1,0,0,0, 0,0,0,1], -1, new(-8, -16, 0, -1), new(-4, -8, 0, -1));

    [Theory]
    [InlineData("face", null, 25, -5, 12)]
    [InlineData("face", "{\"aDeg\":450}", 25, -10, 11)]
    [InlineData("face", "{\"aDeg\":-90,\"xMm\":-16,\"yMm\":0}", 33, -8, 7)]
    [InlineData("table", "{\"aDeg\":90,\"xMm\":0,\"yMm\":-8}", 1, 10, 26)]
    public void ComposesOnlyTheSelectedChain(string output, string? json, double x, double y, double z)
    {
        JsonElement? axes = json == null ? null : JsonSerializer.Deserialize<JsonElement>(json);
        var result = Fixture().Preview("test", output, [1, 2, 3], null, axes);
        using var doc = JsonDocument.Parse(result);
        Assert.Equal(new[] { x, y, z }, doc.RootElement.GetProperty("pointInBaseMm").Deserialize<double[]>());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"zMm\":0}")]
    [InlineData("{\"xMm\":null}")]
    [InlineData("{\"xMm\":-16.0000000000000001}")]
    [InlineData("{\"yMm\":1e-500}")]
    [InlineData("{\"aDeg\":1e500}")]
    [InlineData("{\"aDeg\":1,\"aDeg\":0}")]
    public void RefusesInvalidOrRoundedAxes(string json)
    {
        var axes = JsonSerializer.Deserialize<JsonElement>(json);
        var error = Assert.Throws<McpException>(() => Fixture().Preview("test", "face", [1, 2, 3], null, axes));
        Assert.Equal("EQUIPMENT_AXES", error.Message);
    }

    [Fact]
    public void RefusesMalformedPointsAndOverflow()
    {
        var axes = JsonSerializer.SerializeToElement(new { aDeg = 45 });
        foreach (double[] point in new double[][] { [1, 2], [0, 0, double.NaN], [0, double.MaxValue, double.MaxValue] })
        {
            var error = Assert.Throws<McpException>(() => Fixture().Preview("test", "face", point, null, axes));
            Assert.Equal("EQUIPMENT_POINT", error.Message);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("1234")]
    [InlineData("AC60782147F4B4B27E1BE7A6BC6E314E48AA7EAE9CC99CDC0375F04D0A5DFD71")]
    public async Task ValidatesDigestBeforeFileAccess(string digest)
    {
        var error = await Assert.ThrowsAsync<McpException>(() =>
            EquipmentTools.InspectMillingEquipment("missing.xml", digest));
        Assert.Equal("EQUIPMENT_DIGEST_FORMAT", error.Message);
    }

    [Theory]
    [InlineData("relative.xml")]
    [InlineData(@"C:\parts\..\machine.xml")]
    [InlineData(@"C:\parts\machine.xml:extra.xml")]
    [InlineData(@"C:\parts\machine.osd")]
    public async Task RequiresLocalXml(string path)
    {
        var error = await Assert.ThrowsAsync<McpException>(() =>
            EquipmentTools.InspectMillingEquipment(path, new string('0', 64)));
        Assert.Equal("EQUIPMENT_PATH", error.Message);
    }

    [Fact]
    public async Task HonorsCancellationBeforePathValidation()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EquipmentTools.InspectMillingEquipment("", "", new CancellationToken(true)));
    }

    [Fact]
    public async Task OnlyPinnedBytesCanReachXmlParsing()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("mm-equipment-");
        var path = Path.Combine(folder.FullName, "private-equipment.xml");
        try
        {
            byte[] data = "<not-xml"u8.ToArray();
            await File.WriteAllBytesAsync(path, data);
            string pin = Convert.ToHexStringLower(SHA256.HashData(data));
            await Reject(pin, "EQUIPMENT_SOURCE_UNSUPPORTED");
            await Reject(new string('0', 64), "EQUIPMENT_DIGEST_MISMATCH");
            Assert.Equal(data, await File.ReadAllBytesAsync(path));
            await File.WriteAllBytesAsync(path, new byte[16385]);
            await Reject(pin, "EQUIPMENT_TOO_LARGE");
            Assert.Single(folder.GetFileSystemInfos());
        }
        finally
        {
            File.Delete(path);
            folder.Delete();
        }

        async Task Reject(string digest, string code)
        {
            var error = await Assert.ThrowsAsync<McpException>(() =>
                EquipmentTools.InspectMillingEquipment(path, digest));
            Assert.Equal(code, error.Message);
        }
    }
}
