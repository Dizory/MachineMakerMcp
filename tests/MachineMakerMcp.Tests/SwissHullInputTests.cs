using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class SwissHullInputTests
{
    [Fact]
    public async Task ReusesOnlyPinnedSiblingHullsWithMatchingMatrices()
    {
        var folder = Directory.CreateTempSubdirectory("mm-pins-");
        string? output = null;
        try
        {
            string path = Path.Combine(folder.FullName, "template.xml");
            string osd = Path.Combine(folder.FullName, "base.osd");
            string ch = Path.Combine(folder.FullName, "base.ch");
            await File.WriteAllTextAsync(path, """
                <SCCollection><SCType ID="Original" Enabled="True" Type="AbstractMachine">
                  <Schema><ImageFile DefaultValue="base.osd" CHFileName="base.ch"/></Schema>
                  <Name/><GUID/><SCType ID="MachineMakerVersion"/><MachineStateParameters/>
                </SCType></SCCollection>
                """);
            File.WriteAllBytes(osd, Osd(Identity()));
            File.WriteAllBytes(ch, Hull(Identity()));
            object Pin(string file) => new { path = file, sha256 = OsdTools.Hash(File.ReadAllBytes(file)) };
            System.Text.Json.JsonElement Definition() => System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                name = "Copy", template = Pin(path), images = new { Schema = Pin(osd) }, hulls = new { Schema = Pin(ch) }
            });
            using var result = System.Text.Json.JsonDocument.Parse(await OsdTools.CreateKinematicDraft(Definition()));
            output = result.RootElement.GetProperty("folder").GetString();
            Assert.Equal(File.ReadAllBytes(ch), File.ReadAllBytes(Path.Combine(output!, "Images", "Schema.ch")));
            Assert.DoesNotContain("MachineMakerVersion", File.ReadAllText(result.RootElement.GetProperty("path").GetString()!));
            var other = Identity();
            other[3] = 1;
            File.WriteAllBytes(ch, Hull(other));
            var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.CreateKinematicDraft(Definition()));
            Assert.Contains("CH_MATRIX_MISMATCH", error.Message);
        }
        finally
        {
            folder.Delete(true);
            if (output != null) Directory.Delete(output, true);
        }
    }

    [Theory]
    [InlineData(2.38e-6)]
    [InlineData(7.2e-7)]
    public void AcceptsRotationRoundoffAndVerifiesOriginalMatrix(double error)
    {
        double c = (float)Math.Sqrt((1 + error) / 2);
        double[] matrix =
        [
            c, -c, 0, 17,
            c, c, 0, -23,
            0, 0, 1, 5,
            0, 0, 0, 1
        ];
        byte[] source = Osd(matrix);
        byte[] original = [.. source];

        Assert.False(AssemblyTools.IsRigid(matrix));
        var accepted = SwissHulls.ValidateOsd(source, default);
        Assert.Equal(matrix, accepted);
        Assert.Equal(original, source);
        Assert.Equal(1, SwissHulls.Verify(Hull(matrix), accepted, default).Hulls);

        matrix[0] = Math.BitIncrement(matrix[0]);
        Assert.Equal("CH_MATRIX_MISMATCH",
            Assert.Throws<McpException>(() => SwissHulls.Verify(Hull(matrix), accepted, default)).Message);
    }

    [Theory]
    [InlineData(0, -1)]        // Reflection.
    [InlineData(0, 1.00001)]   // Scale.
    [InlineData(1, 0.00001)]   // Shear.
    public void RejectsNonRigidTransforms(int index, double value)
    {
        double[] matrix = Identity();
        matrix[index] = value;

        Assert.Equal(ChWorker.InputError,
            Assert.Throws<McpException>(() => SwissHulls.ValidateOsd(Osd(matrix), default)).Message);
    }

    [Fact]
    public void RejectsPerspectiveEvenBelowRotationTolerance()
    {
        double[] matrix = Identity();
        matrix[12] = 1e-10;

        Assert.Throws<InvalidDataException>(() => SwissHulls.ValidateOsd(Osd(matrix), default));
    }

    private static double[] Identity() =>
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1
    ];

    private static byte[] Osd(double[] matrix)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        WriteHeader(writer, "OpenGL stream file (version 2.00)"u8, 2);
        writer.Write((byte)7); // Matrix.
        WriteMatrix(writer, matrix);
        writer.Write((byte)0); // Begin.
        writer.Write(4); // Triangles.
        foreach (var (x, y) in new (float, float)[] { (0, 0), (1, 0), (0, 1) })
        {
            writer.Write((byte)3); // Vertex.
            writer.Write(x);
            writer.Write(y);
            writer.Write(0f);
        }
        writer.Write((byte)1); // End.
        return buffer.ToArray();
    }

    private static byte[] Hull(double[] matrix)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        WriteHeader(writer, "CH stream file (version 1.00)"u8, 1);
        writer.Write((byte)9); // PMode.
        writer.Write(1); // Low.
        writer.Write((byte)1); // Matrix.
        WriteMatrix(writer, matrix);
        writer.Write((byte)0); // Begin.
        foreach (var (x, y) in new (double, double)[] { (17, -23), (18, -23), (17, -22) })
        {
            writer.Write((byte)3); // Vertex.
            writer.Write(x);
            writer.Write(y);
            writer.Write(5d);
        }
        writer.Write((byte)5); // Triangle.
        writer.Write(0);
        writer.Write(1);
        writer.Write(2);
        writer.Write((byte)2); // End.
        return buffer.ToArray();
    }

    private static void WriteHeader(BinaryWriter writer, ReadOnlySpan<byte> signature, int version)
    {
        writer.Write((byte)signature.Length);
        writer.Write(signature);
        writer.Write(new byte[100 - signature.Length]);
        writer.Write(version);
    }

    private static void WriteMatrix(BinaryWriter writer, double[] matrix)
    {
        for (int col = 0; col < 4; col++)
        for (int row = 0; row < 4; row++)
            writer.Write(matrix[4 * row + col]);
    }
}
