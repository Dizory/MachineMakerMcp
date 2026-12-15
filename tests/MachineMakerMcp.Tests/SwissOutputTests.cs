using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissOutputTests : IDisposable
{
    private const string Id = "MM_0123456789abcdef0123456789abcdef";
    private const string Guid = "{1f85174e-4bea-4c4e-a430-51b786bd41b6}";
    private const string Editor = "19.0.0.5";
    private const int Matrix = 105;
    private const int MatrixEnd = Matrix + 129;
    private const string BaseImage = """<ImageFile DefaultValue="Images\Base.osd"/>""";
    private const string Z2Image = """<ImageFile DefaultValue="Images\AxisZ2.osd"/>""";
    private const string BImage = """<ImageFile DefaultValue="Images\AxisB.osd"/>""";
    private const string BImageWithCh = """<ImageFile DefaultValue="Images\AxisB.osd" CHFileName="Images\AxisB.ch"/>""";
    private const string SpindleBranches = """
        <AxisZ1>
          <AxisC1><ImageFile DefaultValue="Images\AxisC1.osd"/><MainSpindle/></AxisC1>
        </AxisZ1>
        <AxisX2>
          <AxisZ2>
            <AxisC2><ImageFile DefaultValue="Images\AxisC2.osd"/><SubSpindle/></AxisC2>
          </AxisZ2>
        </AxisX2>
        """;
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

    [Fact]
    public async Task ReturnsFourImagesInOrdinalOrderWhenSpindlesAreIncluded()
    {
        var images = WriteFiles(Xml("", spindleBranches: SpindleBranches), includeSpindles: true);

        var result = await Verify(images, includeSpindles: true);

        Assert.Equal(["Images/AxisB.osd", "Images/AxisC1.osd", "Images/AxisC2.osd", "Images/AxisX1.osd",
            Id + ".xml"], result.Files.Select(row => row.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifiesChLinkAndInventoriesOnlySavedCh(bool saveHull)
    {
        var images = WriteFiles(Xml("").Replace(BImage, BImageWithCh, StringComparison.Ordinal));
        var hull = saveHull ? WriteHull(images["AxisB"]) : null;

        var result = await Verify(images, chStems: ["AxisB"], hulls: hull is null ? null : [hull]);

        string[] paths = ["Images/AxisB.osd", "Images/AxisX1.osd", Id + ".xml"];
        if (hull != null)
        {
            paths = [hull.Model, .. paths];
            byte[] saved = File.ReadAllBytes(Path.Combine(folder.FullName, hull.Model));
            Assert.Equal(new MillingInventory.Entry(hull.Model, saved.Length, OsdTools.Hash(saved)), result.Files[0]);
            Assert.Equal(new ChStream.Summary(1, 1, 1, 3, 1), hull.Geometry);
        }
        Assert.Equal(paths, result.Files.Select(row => row.Path));
    }

    [Theory]
    [InlineData(BImage, true)]
    [InlineData(BImageWithCh, false)]
    [InlineData("""<ImageFile DefaultValue="Images\AxisB.osd" CHFileName="Images\AxisX1.ch"/>""", true)]
    [InlineData("""<ImageFile DefaultValue="Images\AxisX1.osd" CHFileName="Images\AxisB.ch"/>""", true)]
    [InlineData("""<ImageFile DefaultValue="Images\AxisB.osd" CHFileName="Images\..\AxisB.ch"/>""", true)]
    [InlineData("""<ImageFile DefaultValue="Images\AxisB.osd"/><Extra CHFileName="Images\AxisB.ch"/>""", true)]
    public async Task RejectsMissingUnexpectedOrMisboundChLinks(string link, bool expectHull)
    {
        var images = WriteFiles(Xml("").Replace(BImage, link, StringComparison.Ordinal));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Verify(images, chStems: expectHull ? ["AxisB"] : null));
        Assert.Equal("SWISS_CH_BINDING", error.Message);
    }

    [Theory]
    [InlineData("CH digest")]
    [InlineData("OSD digest")]
    [InlineData("hull stem")]
    [InlineData("missing CH")]
    public async Task RejectsMismatchedChFilesAndSourceHashes(string mismatch)
    {
        var images = WriteFiles(Xml("").Replace(BImage, BImageWithCh, StringComparison.Ordinal));
        var hull = WriteHull(images["AxisB"]);
        switch (mismatch)
        {
            case "CH digest":
                var path = Path.Combine(folder.FullName, hull.Model);
                byte[] saved = File.ReadAllBytes(path);
                saved[^1] ^= 1;
                File.WriteAllBytes(path, saved);
                break;
            case "OSD digest":
                hull = hull with { SourceOsdSha256 = OsdTools.Hash(images["AxisX1"]) };
                break;
            case "hull stem":
                hull = hull with { Model = "Images/AxisX1.ch" };
                break;
            case "missing CH":
                File.Delete(Path.Combine(folder.FullName, hull.Model));
                break;
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Verify(images, chStems: ["AxisB"], hulls: [hull]));
        Assert.Equal("SWISS_OUTPUT_INVALID", error.Message);
    }

    [Fact]
    public void RejectsHullMatrixFromAnotherNode()
    {
        byte[] source = Image(17);
        double[] otherMatrix = [1, 0, 0, -23, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

        var error = Assert.Throws<McpException>(() => SwissHulls.Verify(Hull(source), otherMatrix, default));
        Assert.Equal("CH_MATRIX_MISMATCH", error.Message);
    }

    [Fact]
    public async Task ReturnsBaseAndZ2ImagesInOrdinalOrder()
    {
        var images = WriteFiles(XmlWithBaseAndZ2(), additionalStems: ["Base", "AxisZ2"]);

        var result = await Verify(images, nodeRoles: ["Base", "Z2"]);

        Assert.Equal(["Images/AxisB.osd", "Images/AxisX1.osd", "Images/AxisZ2.osd", "Images/Base.osd",
            Id + ".xml"], result.Files.Select(row => row.Path));
    }

    [Fact]
    public async Task RejectsDuplicateAdditionalRoles()
    {
        var images = WriteFiles(XmlWithBaseAndZ2(), additionalStems: ["Base", "AxisZ2"]);

        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images, nodeRoles: ["Base", "Z2", "Base"]));
    }

    [Theory]
    [InlineData(BaseImage, """<ImageFile DefaultValue="Images\AxisZ2.osd"/>""")]
    [InlineData(BaseImage, """<Extra><ImageFile DefaultValue="Images\Base.osd"/></Extra>""")]
    [InlineData(BaseImage, BaseImage + "<Matrix/>")]
    [InlineData(Z2Image, Z2Image + "<Matrix/>")]
    [InlineData("</AxisZ2>", "</AxisZ2><AxisZ2/>")]
    public async Task RejectsInvalidAdditionalImageXml(string oldValue, string newValue)
    {
        string xml = XmlWithBaseAndZ2().Replace(oldValue, newValue, StringComparison.Ordinal);
        var images = WriteFiles(xml, additionalStems: ["Base", "AxisZ2"]);

        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images, nodeRoles: ["Base", "Z2"]));
    }

    [Fact]
    public async Task RejectsSpindleImageOnTheSocketInsteadOfTheAxis()
    {
        string branches = SpindleBranches.Replace(
            """<ImageFile DefaultValue="Images\AxisC1.osd"/><MainSpindle/>""",
            """<MainSpindle><ImageFile DefaultValue="Images\AxisC1.osd"/></MainSpindle>""",
            StringComparison.Ordinal);
        var images = WriteFiles(Xml("", spindleBranches: branches), includeSpindles: true);

        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images, includeSpindles: true));
    }

    [Fact]
    public async Task RejectsSpindleImagesWithoutOptIn()
    {
        var images = WriteFiles(Xml("", spindleBranches: SpindleBranches), includeSpindles: true);

        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images));
        images.Remove("AxisC1");
        images.Remove("AxisC2");
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images));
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

    [Theory]
    [InlineData("<AxisB>", "<AxisB><Scale DefaultValue='-1'/>")]
    [InlineData("<AxisB>", "<AxisB><SCType ID='Direction'/>")]
    [InlineData("<AxisB>", "<AxisB><Matrix/>")]
    [InlineData("<AxisB>", "<AxisB><Point/>")]
    [InlineData("<AxisB>", "<AxisB><DesignTimeAxisValue DefaultValue='45'/>")]
    [InlineData("<AxisB>", "<AxisB><AxisType DefaultValue='Linear'/>")]
    [InlineData("<AxisB>", "<AxisB><SCType ID='ParameterName' DefaultValue='AxisC2Pos'/>")]
    [InlineData("<AxisB>", "<AxisB><Scale DefaultValue='1'/><SCType ID='Scale' DefaultValue='1'/>")]
    [InlineData("<AxisB>", "<AxisB ID='AxisX1'>")]
    [InlineData("<AxisX1>", "<AxisX1 ID='AxisB'>")]
    [InlineData("<AxisB>", "<AxisB ID=''>")]
    public async Task RejectsChangedManualBDeclaration(string original, string replacement)
    {
        var images = WriteFiles(Xml("").Replace(original, replacement, StringComparison.Ordinal));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images));
        Assert.Equal("SWISS_OUTPUT_INVALID", error.Message);
    }

    [Theory]
    [InlineData("<SCType ID='Scale' DefaultValue='1.0'/>")]
    [InlineData("<Scale ID='Scale' DefaultValue='1'/>")]
    public async Task AcceptsExplicitManualBDefaults(string scale)
    {
        var xml = Xml("").Replace("<AxisX1>", "<AxisX1 ID='AxisX1'>")
            .Replace("<AxisB>", $"<AxisB ID='AxisB'>{scale}" +
                "<AxisType DefaultValue='Rotary'/><ParameterName DefaultValue='AxisBPos'/>");
        await Verify(WriteFiles(xml));
    }

    [Theory]
    [InlineData(0, "<SCType ID='DesignTimeValue' DefaultValue='12.5'/>")]
    [InlineData(0, "<SCType ID='InitialValue' DefaultValue='37.5'/>")]
    [InlineData(0, "<d:DesignTimeValue xmlns:d='urn:unknown' DefaultValue='12.5'/>")]
    [InlineData(12.5, "<DesignTimeValue ID='Other' DefaultValue='12.5'/>")]
    [InlineData(12.5, "<DesignTimeValue DefaultValue='12.5'/><SCType ID='DesignTimeValue' DefaultValue='45'/>")]
    public async Task RejectsAmbiguousSavedDesignAngle(double design, string declaration)
    {
        var images = WriteFiles(Xml(declaration));
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images, design));
    }

    [Theory]
    [InlineData(12.5, """<DesignTimeValue ID="DesignTimeValue" DefaultValue="12.5"/>""")]
    [InlineData(0, "")]
    public async Task AcceptsMatchingAngleIdentifiers(double design, string declaration)
    {
        var images = WriteFiles(Xml(declaration).Replace("<InitialValue ", "<InitialValue ID='InitialValue' "));
        await Verify(images, design);
    }

    [Theory]
    [InlineData(30, 0, "30", "0")]
    [InlineData(0, 90, "0", "90")]
    [InlineData(90, 45, "90", "45")]
    [InlineData(12.5, 73.75, "12.5", "73.75")]
    [InlineData(45.25, 12.5, "45.25", "12.5")]
    public async Task VerifiesTheSavedInitialAndDesignAngles(
        double initial, double design, string savedInitial, string savedDesign)
    {
        var images = WriteFiles(Xml(DesignNode(savedDesign), savedInitial));
        await Verify(images, design, initial);
    }

    [Theory]
    [InlineData(-4.5, 6.25, -8.75, "-4.5", "6.25", "-8.75")]
    [InlineData(0, 0, 0, "0", "0", "0")]
    public async Task VerifiesTheSavedCenterAndThickness(
        double x, double y, double z, string savedX, string savedY, string savedZ)
    {
        var images = WriteFiles(Xml("", centerX: savedX, centerY: savedY, centerZ: savedZ, thickness: "23.75"));
        await Verify(images, center: (x, y, z), thickness: 23.75);
    }

    [Theory]
    [InlineData(".")]
    [InlineData(",")]
    public async Task VerifiesFractionalHolderCoordinatesWithEitherDecimalSeparator(string separator)
    {
        var holders = new SwissTools.HolderPositions([-0.000125, 2.25, -3.5], [4.75, -5.125, 0]);
        var images = WriteFiles(Xml("",
            latheCoordinates: HolderCoordinates($"-3{separator}5", $"1{separator}25E-4", $"-2{separator}25"),
            axialCoordinates: HolderCoordinates($"5{separator}125", $"-4{separator}75", "0")));

        await Verify(images, holders: holders);
    }

    [Theory]
    [InlineData("X", "3", "")]
    [InlineData("Y", "-1", "<Y DefaultValue=\"-1\"/><Y DefaultValue=\"-1\"/>")]
    [InlineData("Z", "-2", "<Z DefaultValue=\"2\"/>")]
    [InlineData("X", "-2", "<X DefaultValue=\"NaN\"/>")]
    [InlineData("Y", "-1", "<Y DefaultValue=\"-1.000000000000001\"/>")]
    [InlineData("Z", "-3", "<Z DefaultValue=\"Infinity\"/>")]
    [InlineData("Z", "-3", "<Z/>")]
    [InlineData("X", "-2", "<X DefaultValue=\"-2,0.0\"/>")]
    public async Task RejectsMissingDuplicateOrChangedHolderCoordinates(string axis, string value, string replacement)
    {
        string xml = Xml("");
        string element = DimensionNode(axis, value);
        Assert.Contains(element, xml);
        var images = WriteFiles(xml.Replace(element, replacement, StringComparison.Ordinal));

        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images));
    }

    [Theory]
    [InlineData("LatheTools", "<OffsetX DefaultValue='0.1'/>")]
    [InlineData("LatheTools", "<OffsetY DefaultValue='-1'/>")]
    [InlineData("LatheTools", "<OffsetZ DefaultValue='1E-12'/>")]
    [InlineData("LatheTools", "<Step DefaultValue='1'/>")]
    [InlineData("AxialTools", "<OffsetX DefaultValue='-0,1'/>")]
    [InlineData("AxialTools", "<OffsetY DefaultValue='NaN'/>")]
    [InlineData("AxialTools", "<OffsetZ/>")]
    [InlineData("AxialTools", "<Step DefaultValue='3'/>")]
    [InlineData("AxialTools", "<StepY DefaultValue='4'/>")]
    [InlineData("LatheTools", "<StepY DefaultValue='4'/>")]
    [InlineData("AxialTools", "<StepY DefaultValue='0'/><StepY DefaultValue='0'/>")]
    [InlineData("LatheTools", "<SCType ID='OffsetX' DefaultValue='1'/>")]
    [InlineData("AxialTools", "<OffsetX DefaultValue='0'><X DefaultValue='2'/></OffsetX>")]
    public async Task RejectsIncompatibleHolderGroupSettings(string group, string setting)
    {
        var images = WriteFiles(Xml("").Replace($"<{group}>", $"<{group}>{setting}"));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images));
        Assert.Equal("SWISS_OUTPUT_INVALID", error.Message);
    }

    [Fact]
    public async Task AcceptsNeutralGroupsWithSplitHeadHolderCoordinates()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string neutral = """
            <OffsetX DefaultValue="0" Visible="False"/><OffsetY DefaultValue="-0,0"/>
            <OffsetZ DefaultValue="+0.0"/><Step DefaultValue="0e3"/>
            """;
        var holders = new SwissTools.HolderPositions([9.25, -40.25, 7.25], [-32, -5.25, -1.5]);
        var disabled = string.Concat(Enumerable.Range(2, 8).Select(i =>
            $"<Tool{i}><Enabled DefaultValue='False'/></Tool{i}>"));
        var xml = Xml("", "45.25", latheCoordinates: HolderCoordinates("7.25", "-9.25", "40.25"),
                axialCoordinates: HolderCoordinates("5.25", "32", "1.5"))
            .Replace("<LatheTools>", $"<LatheTools>{neutral}")
            .Replace("<AxialTools>", $"<AxialTools>{neutral}<StepY DefaultValue='0' Visible='False'/>")
            .Replace("</Tool1>", "</Tool1>" + disabled)
            .Replace("<AxisB>", "<ODTools><ODTurnToolsBlock><ODTurnTools/></ODTurnToolsBlock></ODTools>" +
                "<AxisB><AxialBlock><AxialBlockNode><MainAxialTools/></AxialBlockNode></AxialBlock>");

        // Only the holder coordinates model the split head. Both surfaces are synthetic triangles.
        var triangle = OsdMeshWriter.Encode(new OsdMesh([[0,0,0], [1,0,0], [0,1,0]], [[0,1,2]]),
            [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1], "SprutCAM", [1,1,1], default);
        var inventory = await Verify(WriteFiles(xml, surface: triangle), initial: 45.25, holders: holders);
        var file = inventory.Files.Single(f => f.Path == Id + ".xml");
        var pins = inventory.Files.Where(f => f.Path.EndsWith(".osd", StringComparison.Ordinal))
            .Select(f => new MachineImagePin(Path.GetFileNameWithoutExtension(f.Path), f.Sha256)).ToArray();
        var audit = new SwissAuditArguments(Path.Combine(folder.FullName, file.Path), file.Sha256,
            ["AxisX1", "AxisB"], pins);
        var axes = JsonSerializer.Deserialize<JsonElement>("""
            [{"role":"B","parentRole":"X1","axis":"B","connection":"Rotary","directionInBaseAtHome":[1,0,0],
              "units":"deg","min":0,"max":90,"home":45.25,"limitsEnabled":true,"control":"Manual"}]
            """);
        var request = audit.ForHead(45.25, axes);
        Assert.NotNull(request);
        var report = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(
            request.Path, request.SourceSha256, request.RequiredBodies, expectedImages: request.ExpectedImages,
            expectedAxes: request.ExpectedAxes, swissHeadAnglesDeg: request.SwissHeadAnglesDeg));
        Assert.True(report.GetProperty("imageComparison").GetProperty("matches").GetBoolean());
        Assert.True(report.GetProperty("xmlAxisComparison").GetProperty("matches").GetBoolean());
        Assert.False(report.GetProperty("complete").GetBoolean());
        var heads = report.GetProperty("swissHeads");
        Assert.Equal(3, heads.GetArrayLength());
        foreach (var head in heads.EnumerateArray())
            CheckOrigin(head, "lathe7", 7.25, -9.25, 40.25);
        CheckOrigin(heads[0], "axial11", 17.75, 6.75, 39.25);
        CheckOrigin(heads[1], "axial11", 17.75, -3.78680688084394, 61.53195410662909);
        CheckOrigin(heads[2], "axial11", 17.75, -26.75, 69.75);

        static void CheckOrigin(JsonElement head, string key, double x, double y, double z)
        {
            var matrix = head.GetProperty("holders").GetProperty(key);
            Assert.Equal(x, matrix[3].GetDouble(), 8);
            Assert.Equal(y, matrix[7].GetDouble(), 8);
            Assert.Equal(z, matrix[11].GetDouble(), 8);
        }
    }

    [Fact]
    public async Task RejectsHolderPositionsWithInvalidDimensions()
    {
        var images = WriteFiles(Xml(""));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Verify(images, holders: new SwissTools.HolderPositions([1, 2], [1, 2, 3])));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Verify(images, holders: new SwissTools.HolderPositions([1, 2, 3], [1, 2, 3, 4])));
    }

    [Theory]
    [InlineData("CenterX", "-4.5", null)]
    [InlineData("CenterY", "6.25", null)]
    [InlineData("CenterZ", "-8.75", null)]
    [InlineData("Thickness", "23.75", null)]
    [InlineData("CenterX", "-4.5", "12.5")]
    [InlineData("CenterY", "6.25", "-25.25")]
    [InlineData("CenterZ", "-8.75", "37.75")]
    [InlineData("Thickness", "23.75", "10")]
    [InlineData("CenterX", "-4.5", "6.25")]
    [InlineData("CenterY", "6.25", "-4.5")]
    [InlineData("CenterZ", "-8.75", "0")]
    [InlineData("Thickness", "23.75", "0")]
    [InlineData("CenterX", "-4.5", "NaN")]
    [InlineData("Thickness", "23.75", "Infinity")]
    public async Task RejectsMissingOrChangedDimensions(string field, string savedValue, string? replacementValue)
    {
        string xml = Xml("", centerX: "-4.5", centerY: "6.25", centerZ: "-8.75", thickness: "23.75");
        string element = DimensionNode(field, savedValue);
        Assert.Contains(element, xml);
        var images = WriteFiles(xml.Replace(element,
            replacementValue is null ? "" : DimensionNode(field, replacementValue), StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Verify(images, center: (-4.5, 6.25, -8.75), thickness: 23.75));
    }

    [Theory]
    [InlineData("CenterX")]
    [InlineData("CenterY")]
    [InlineData("CenterZ")]
    public async Task RequiresEachZeroCenterCoordinateToBeSaved(string field)
    {
        string xml = Xml("", centerX: "0", centerY: "0", centerZ: "0", thickness: "23.75");
        string element = DimensionNode(field, "0");
        Assert.Contains(element, xml);
        var images = WriteFiles(xml.Replace(element, "", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Verify(images, center: (0, 0, 0), thickness: 23.75));
    }

    [Theory]
    [InlineData(45)]
    [InlineData(0.25)]
    public async Task RequiresTheDesignNodeForANonzeroExpectedAngle(double design)
    {
        var images = WriteFiles(Xml(""));
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images, design));
    }

    [Theory]
    [InlineData(12.5, 73.75, "12.75", "73.75")]
    [InlineData(45.25, 12.5, "45.25", "12.75")]
    public async Task RejectsAnAngleMismatch(
        double initial, double design, string savedInitial, string savedDesign)
    {
        var images = WriteFiles(Xml(DesignNode(savedDesign), savedInitial));
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images, design, initial));
    }

    [Fact]
    public async Task RejectsChangedAnglesWithTheSameEffectiveAngle()
    {
        var images = WriteFiles(Xml(DesignNode("74"), "12.75"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images, design: 73.75, initial: 12.5));
    }

    [Theory]
    [InlineData("angle")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public async Task RejectsNonNumericSavedAngles(string invalidAngle)
    {
        var images = WriteFiles(Xml(DesignNode("73.75"), invalidAngle));
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images, design: 73.75, initial: 12.5));

        images = WriteFiles(Xml(DesignNode(invalidAngle), "12.5"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images, design: 73.75, initial: 12.5));
    }

    [Theory]
    [InlineData(-0.25, "-0.25")]
    [InlineData(90.25, "90.25")]
    public async Task RejectsSavedAnglesOutsideTheRangeEvenWhenExpected(double angle, string savedAngle)
    {
        var images = WriteFiles(Xml(DesignNode("73.75"), savedAngle));
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images, design: 73.75, initial: angle));

        images = WriteFiles(Xml(DesignNode(savedAngle), "12.5"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images, design: angle, initial: 12.5));
    }

    [Fact]
    public async Task VerifiesAnglesWithInvariantDecimalSeparators()
    {
        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
        try
        {
            var images = WriteFiles(Xml(DesignNode("73.75"), "12.5"));
            await Verify(images, design: 73.75, initial: 12.5);

            images = WriteFiles(Xml(DesignNode("73.75"), "12,5"));
            await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images, design: 73.75, initial: 12.5));

            images = WriteFiles(Xml(DesignNode("73,75"), "12.5"));
            await Assert.ThrowsAsync<InvalidDataException>(() => Verify(images, design: 73.75, initial: 12.5));
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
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

    private Task<MillingInventory> Verify(IReadOnlyDictionary<string, byte[]> images, double design = 0,
        double initial = 45, (double X, double Y, double Z)? center = null, double thickness = 10,
        SwissTools.HolderPositions? holders = null, bool includeSpindles = false, string[]? nodeRoles = null,
        string[]? chStems = null, SwissHulls.Result[]? hulls = null)
    {
        var (x, y, z) = center ?? (12.5, -25.25, 37.75);
        return SwissOutput.Verify(folder.FullName, Id, Guid, Editor, initial, design, [x, y, z],
            thickness, images, CancellationToken.None, holders, includeSpindles, nodeRoles, chStems, hulls);
    }

    private SwissHulls.Result WriteHull(byte[] source)
    {
        const string model = "Images/AxisB.ch";
        byte[] ch = Hull(source);
        double[] matrix = [1, 0, 0, 17, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        var geometry = SwissHulls.Verify(ch, matrix, default);
        File.WriteAllBytes(Path.Combine(folder.FullName, model), ch);
        return new(model, OsdTools.Hash(source), OsdTools.Hash(ch), geometry);
    }

    private static byte[] Hull(byte[] source)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        var signature = "CH stream file (version 1.00)"u8;
        writer.Write((byte)signature.Length);
        writer.Write(signature);
        writer.Write(new byte[100 - signature.Length]);
        writer.Write(1); // Version.
        writer.Write((byte)9);
        writer.Write(1); // PMode.
        writer.Write((byte)1); // Matrix.
        writer.Write(source.AsSpan(Matrix + 1, 16 * sizeof(double)));
        writer.Write((byte)0); // Begin.
        foreach (var (x, y) in new (double, double)[] { (17, 0), (18, 0), (17, 1) })
        {
            writer.Write((byte)3); // Vertex.
            writer.Write(x);
            writer.Write(y);
            writer.Write(0d);
        }
        writer.Write((byte)5); // Triangle.
        writer.Write(0);
        writer.Write(1);
        writer.Write(2);
        writer.Write((byte)2); // End.
        return buffer.ToArray();
    }

    private Dictionary<string, byte[]> WriteFiles(string xml, bool includeSpindles = false,
        string[]? additionalStems = null, byte[]? surface = null)
    {
        folder.CreateSubdirectory("Images");
        File.WriteAllText(Path.Combine(folder.FullName, Id + ".xml"), xml);
        var images = new Dictionary<string, byte[]> { ["AxisB"] = surface ?? Image(17), ["AxisX1"] = surface ?? Image(-23) };
        if (includeSpindles)
        {
            images.Add("AxisC1", Image(29));
            images.Add("AxisC2", Image(-13));
        }
        foreach (string stem in additionalStems ?? [])
            images.Add(stem, Image(7));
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

    private static string DesignNode(string value) => $"""<DesignTimeValue DefaultValue="{value}"/>""";

    private static string XmlWithBaseAndZ2() =>
        Xml("", spindleBranches: $"{BaseImage}<AxisX2><AxisZ2>{Z2Image}</AxisZ2></AxisX2>");

    private static string DimensionNode(string field, string value) => $"""<{field} DefaultValue="{value}"/>""";

    private static string HolderCoordinates(string x, string y, string z) =>
        DimensionNode("X", x) + DimensionNode("Y", y) + DimensionNode("Z", z);

    private static string Xml(string designNode, string initial = "45", string centerX = "12.5",
        string centerY = "-25.25", string centerZ = "37.75", string thickness = "10",
        string? latheCoordinates = null, string? axialCoordinates = null, string spindleBranches = "") => $$"""
        <SCCollection>
          <SCType ID="{{Id}}" Caption="{{Id}}" Type="SwissLathe2ChannelTemplate" Enabled="True">
            <GUID DefaultValue="{{Guid}}"/>
            <Name DefaultValue="{{Id}}"/>
            <SCType ID="MachineMakerVersion" Type="String" Enabled="False" IsNightBuildVersion="False" DefaultValue="{{Editor}}"/>
            <MachineDimensions>
              <BAxis>
                <Enabled DefaultValue="True"/>
                <CenterX DefaultValue="{{centerX}}"/>
                <CenterY DefaultValue="{{centerY}}"/>
                <CenterZ DefaultValue="{{centerZ}}"/>
              </BAxis>
              <LatheTools><Tool1><N DefaultValue="7"/><Enabled DefaultValue="True"/>{{latheCoordinates ?? HolderCoordinates("3", "-1", "-2")}}</Tool1></LatheTools>
              <AxialTools><Thickness DefaultValue="{{thickness}}"/><Tool1><N DefaultValue="11"/><Enabled DefaultValue="True"/>{{axialCoordinates ?? HolderCoordinates("-2", "-1", "-3")}}</Tool1></AxialTools>
            </MachineDimensions>
            <MachineStateParameters>
              <AxisBPos>
                <AxisControl DefaultValue="Manual"/>
                <Min DefaultValue="0"/>
                <Max DefaultValue="90"/>
                <InitialValue DefaultValue="{{initial}}"/>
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
              {{spindleBranches}}
            </Schema>
          </SCType>
          <SCType ID="SchemeContentHash" Type="String" Enabled="False" DefaultValue="synthetic"/>
        </SCCollection>
        """;
}
