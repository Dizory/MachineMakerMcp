using System.Security.Cryptography;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class EquipmentTests
{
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
