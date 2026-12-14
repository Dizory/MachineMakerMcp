using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MachineMakerMcp.Tests;

public sealed class SwissOutputTests : IDisposable
{
    private const string Id = "MM_0123456789abcdef0123456789abcdef";
    private const string Guid = "{1f85174e-4bea-4c4e-a430-51b786bd41b6}";
    private const string Editor = "19.0.0.5";
    private const int Matrix = 105;
    private const int MatrixEnd = Matrix + 129;
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-swiss-output-");

    public void Dispose() => folder.Delete(recursive: true);

    [Theory]
    [InlineData(0, "")]
    [InlineData(0, """<DesignTimeValue DefaultValue="0"/>""")]
    [InlineData(45, """<DesignTimeValue DefaultValue="45"/>""")]
    public async Task ReturnsSortedHashesOfSavedBytes(double design, string designNode)
    {
        var images = WriteFiles(Xml(designNode));
        byte[] adjusted = (byte[])images["AxisB"].Clone();
        BinaryPrimitives.WriteDoubleLittleEndian(adjusted.AsSpan(Matrix + 1), 1 + 5e-9);
        File.WriteAllBytes(Path.Combine(folder.FullName, "Images/AxisB.osd"), adjusted);

        var result = await Verify(images, design);
        Assert.Equal("mm.swiss-files/1", result.Schema);
        Assert.Equal(["Images/AxisB.osd", "Images/AxisX1.osd", Id + ".xml"], result.Files.Select(r => r.Path));
        foreach (var row in result.Files)
        {
            byte[] saved = File.ReadAllBytes(Path.Combine(folder.FullName, row.Path));
            Assert.Equal(saved.Length, row.Size);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(saved)), row.Sha256);
        }
    }

    [Theory]
    [InlineData("SwissType2FBMachine", "OtherMachine")]
    [InlineData("SwissLathe2ChannelTemplate", "OtherTemplate")]
    [InlineData("12.5", "12.6")]
    [InlineData("Manual", "Automatic")]
    [InlineData("SchemeContentHash", "MissingHash")]
    [InlineData("DefaultValue=\"10\"", "DefaultValue=\"11\"")]
    [InlineData("90", "91")]
    [InlineData("DefaultValue=\"45\"", "DefaultValue=\"0\"")]
    [InlineData("DefaultValue=\"7\"", "DefaultValue=\"8\"")]
    [InlineData("DefaultValue=\"11\"", "DefaultValue=\"12\"")]
    [InlineData("19.0.0.5", "20.0.1.7")]
    [InlineData(Guid, "{1f85174e-4bea-4c4e-a430-51b786bd41b7}")]
    [InlineData(@"Images\AxisB.osd", @"Images\..\AxisB.osd")]
    [InlineData(@"Images\AxisX1.osd", @"Images\AxisB.osd")]
    [InlineData("<AxisB>", "<AxisB><ImageFile DefaultValue=\"Images\\AxisB.osd\"/>")]
    [InlineData("<AxisB>", "<AxisB><Extra><ImageFile DefaultValue=\"Images\\AxisB.osd\"/></Extra>")]
    [InlineData("<AxisBPos>", "<AxisBPos><Min DefaultValue=\"0\"/>")]
    [InlineData("<SCCollection>", "<!DOCTYPE SCCollection [<!ENTITY x 'unsafe'>]><SCCollection>")]
    public async Task RejectsXmlWithChangedContract(string oldValue, string newValue)
    {
        var images = WriteFiles(Xml("").Replace(oldValue, newValue, StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images));
    }

    [Fact]
    public async Task RequiresTheExpectedDesignValue()
    {
        var images = WriteFiles(Xml(""));
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images, 45));
    }

    [Theory]
    [InlineData("changed matrix")]
    [InlineData("moved matrix")]
    [InlineData("NaN matrix")]
    [InlineData("changed body")]
    [InlineData("missing matrix")]
    [InlineData("duplicate matrix")]
    [InlineData("truncated matrix")]
    public async Task RejectsDamagedImages(string change)
    {
        var images = WriteFiles(Xml(""));
        byte[] damaged = (byte[])images["AxisB"].Clone();
        switch (change)
        {
            case "moved matrix":
                damaged = [.. damaged[..Matrix], .. damaged[MatrixEnd..], .. damaged[Matrix..MatrixEnd]];
                break;
            case "NaN matrix":
                BinaryPrimitives.WriteDoubleLittleEndian(damaged.AsSpan(Matrix + 1), double.NaN);
                break;
            case "changed matrix":
                BinaryPrimitives.WriteDoubleLittleEndian(damaged.AsSpan(Matrix + 1), 1 + 2e-8);
                break;
            case "changed body":
                damaged[^1] = 42;
                break;
            case "missing matrix":
                damaged = [.. damaged[..Matrix], .. damaged[MatrixEnd..]];
                break;
            case "duplicate matrix":
                damaged = [.. damaged, .. damaged[Matrix..MatrixEnd]];
                break;
            case "truncated matrix":
                damaged = damaged[..(MatrixEnd - 1)];
                break;
        }
        File.WriteAllBytes(Path.Combine(folder.FullName, "Images/AxisB.osd"), damaged);
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images));
    }

    [Fact]
    public async Task RejectsExtraEntriesAndMissingFiles()
    {
        var images = WriteFiles(Xml(""));
        string extra = Path.Combine(folder.FullName, "Images", "Unexpected");
        Directory.CreateDirectory(extra);
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images));
        Directory.Delete(extra);
        File.Delete(Path.Combine(folder.FullName, "Images/AxisB.osd"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images));
    }

    [Fact]
    public async Task RejectsOversizeXml()
    {
        var images = WriteFiles(Xml(""));
        using (var stream = File.OpenWrite(Path.Combine(folder.FullName, Id + ".xml")))
            stream.SetLength(MillingInventory.SmallLimit + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images));
    }

    private Task<MillingInventory> Verify(IReadOnlyDictionary<string, byte[]> images, double design = 0) =>
        SwissOutput.Verify(folder.FullName, Id, Guid, Editor, 45, design, images, CancellationToken.None);

    private Dictionary<string, byte[]> WriteFiles(string xml)
    {
        folder.CreateSubdirectory("Images");
        File.WriteAllText(Path.Combine(folder.FullName, Id + ".xml"), xml);
        var images = new Dictionary<string, byte[]> { ["AxisB"] = Image(17), ["AxisX1"] = Image(-23) };
        foreach (var (axis, bytes) in images)
            File.WriteAllBytes(Path.Combine(folder.FullName, "Images", axis + ".osd"), bytes);
        return images;
    }

    private static byte[] Image(double x)
    {
        byte[] bytes = new byte[MatrixEnd + 65];
        "OpenGL stream file (version 2.00)"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(101), 2);
        bytes[Matrix] = 7;
        for (int i = 0; i < 16; i += 5)
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(Matrix + 1 + i * sizeof(double)), 1);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(Matrix + 1 + 12 * sizeof(double)), x);
        bytes[MatrixEnd] = 6;
        return bytes;
    }

    private static string Xml(string designNode) => $$"""
        <SCCollection>
          <SCType ID="{{Id}}" Caption="{{Id}}" Type="SwissLathe2ChannelTemplate" Enabled="True">
            <GUID DefaultValue="{{Guid}}"/>
            <Name DefaultValue="{{Id}}"/>
            <SCType ID="MachineMakerVersion" Type="String" Enabled="False" IsNightBuildVersion="False" DefaultValue="{{Editor}}"/>
            <MachineDimensions>
              <BAxis>
                <Enabled DefaultValue="True"/>
                <CenterX DefaultValue="12.5"/>
                <CenterY DefaultValue="-25.25"/>
                <CenterZ DefaultValue="37.75"/>
              </BAxis>
              <LatheTools><Tool1><N DefaultValue="7"/><Enabled DefaultValue="True"/></Tool1></LatheTools>
              <AxialTools><Thickness DefaultValue="10"/><Tool1><N DefaultValue="11"/><Enabled DefaultValue="True"/></Tool1></AxialTools>
            </MachineDimensions>
            <MachineStateParameters>
              <AxisBPos>
                <AxisControl DefaultValue="Manual"/>
                <Min DefaultValue="0"/>
                <Max DefaultValue="90"/>
                <InitialValue DefaultValue="45"/>
                {{designNode}}
              </AxisBPos>
            </MachineStateParameters>
            <Schema>
              <SCType ID="MechanismType" DefaultValue="SwissType2FBMachine"/>
              <AxisY1>
                <AxisX1>
                  <ImageFile DefaultValue="Images\AxisX1.osd"/>
                  <AxisB><ImageFile DefaultValue="Images\AxisB.osd"/></AxisB>
                </AxisX1>
              </AxisY1>
            </Schema>
          </SCType>
          <SCType ID="SchemeContentHash" Type="String" Enabled="False" DefaultValue="synthetic"/>
        </SCCollection>
        """;
}
