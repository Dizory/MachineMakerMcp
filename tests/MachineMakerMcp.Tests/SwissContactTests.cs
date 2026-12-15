using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissContactTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("mm-swiss-contact-");
    private const string Xml = """
        <SCCollection>
          <SCType Type="SwissLathe2ChannelTemplate" Enabled="True">
            <MachineDimensions>
              <BAxis><Enabled DefaultValue="True"/><CenterX DefaultValue="12.5"/>
                <CenterY DefaultValue="-25.25"/><CenterZ DefaultValue="37.75"/></BAxis>
              <AxialTools><Thickness DefaultValue="10"/></AxialTools>
            </MachineDimensions>
            <MachineStateParameters><AxisBPos>
              <AxisControl DefaultValue="Manual"/><Min DefaultValue="0"/><Max DefaultValue="90"/>
              <InitialValue DefaultValue="0"/>
            </AxisBPos></MachineStateParameters>
            <Schema><SCType ID="MechanismType" DefaultValue="SwissType2FBMachine"/>
              <AxisY1><AxisX1>
                <ImageFile DefaultValue="x.osd" CHFileName="x.ch"/>
                <AxisB><ImageFile DefaultValue="b.osd" CHFileName="b.ch"/></AxisB>
              </AxisX1></AxisY1>
            </Schema>
          </SCType>
        </SCCollection>
        """;

    private static readonly OsdMesh Cube = new(
        [[0,0,0],[10,0,0],[10,10,0],[0,10,0],[0,0,10],[10,0,10],[10,10,10],[0,10,10]],
        [[0,2,1],[0,3,2],[4,5,6],[4,6,7],[0,1,5],[0,5,4],
         [1,2,6],[1,6,5],[2,3,7],[2,7,6],[3,0,4],[3,4,7]]);

    // In X1 relative to the pivot: fixed Y=-5..5, Z=15..25. At zero, B Y=14..24,
    // Z=-5..5. A quarter turn maps (Y,Z) to (-Z,Y), leaving a 9 mm overlap on Z.
    private static readonly double[] X = [1,0,0,12.5, 0,1,0,-30.25, 0,0,1,52.75, 0,0,0,1];
    private static readonly double[] B = [0,0,-1,5, 0,1,0,14, 1,0,0,0, 0,0,0,1];

    [Fact]
    public async Task AuditsSwissHeadPoseWithoutCollisionHulls()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml);
        string[] required = ["AxisX1", "AxisB"];
        var original = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest, required));
        Assert.False(original.TryGetProperty("swissHead", out _));

        var audit = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            required, swissHeadDeg: 90));
        Assert.False(audit.GetProperty("complete").GetBoolean());
        Assert.False(audit.GetProperty("collisionsChecked").GetBoolean());
        var links = audit.GetProperty("links");
        Assert.Equal(2, links.GetArrayLength());
        Assert.All(links.EnumerateArray(), link =>
        {
            Assert.Equal(12, link.GetProperty("osd").GetProperty("surfaceTriangles").GetInt32());
            Assert.Equal("unassigned", link.GetProperty("ch").GetProperty("status").GetString());
        });

        var head = audit.GetProperty("swissHead");
        Assert.Equal("X1", head.GetProperty("frame").GetString());
        Assert.Equal("mm", head.GetProperty("units").GetString());
        Assert.Equal(0, head.GetProperty("initialDeg").GetDouble());
        Assert.Equal(0, head.GetProperty("designDeg").GetDouble());
        Assert.Equal(90, head.GetProperty("angleDeg").GetDouble());
        Assert.Equal(90, head.GetProperty("effectiveDeg").GetDouble());
        var fixedToX1 = head.GetProperty("fixedToX1").Deserialize<double[]>()!;
        var rotatingToX1 = head.GetProperty("rotatingToX1").Deserialize<double[]>()!;
        EqualValues(X, fixedToX1);
        double[] expectedRotating = [1,0,0,12.5, 0,0,-1,-20.25, 0,1,0,51.75, 0,0,0,1];
        EqualValues(expectedRotating, rotatingToX1);

        // B maps vertex (10,0,0) to (5,14,10). In X1 at zero the point is
        // (22.5,-11.25,32.75). About the pivot its Y/Z offsets go from (14,-5) to (5,14).
        EqualValues([22.5,-30.25,52.75], Place(fixedToX1, 10, 0, 0));
        EqualValues([22.5,-20.25,51.75], Place(rotatingToX1, 10, 0, 0));
        AssertInconclusiveSeparation(head.GetProperty("surfaceSeparation"));

        var (missingPath, missingDigest) = WriteOsdOnlyAudit(Xml.Replace("x.osd", "missing.osd")
            .Replace("""<InitialValue DefaultValue="0"/>""",
                """<InitialValue DefaultValue="15"/><DesignTimeValue DefaultValue="90"/>"""));
        var missing = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(missingPath,
            missingDigest, required, swissHeadDeg: 90)).GetProperty("swissHead");
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("fixedToX1").ValueKind);
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("fixedSnaps").ValueKind);
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("fixedBoundsMm").ValueKind);
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("surfaceSeparation").ValueKind);
        Assert.Equal(15, missing.GetProperty("initialDeg").GetDouble());
        Assert.Equal(90, missing.GetProperty("designDeg").GetDouble());
        Assert.Equal(0, missing.GetProperty("effectiveDeg").GetDouble());
        EqualValues([1,0,0,12.5, 0,1,0,-11.25, 0,0,1,32.75, 0,0,0,1],
            missing.GetProperty("rotatingToX1").Deserialize<double[]>()!);

        static double[] Place(double[] matrix, double x, double y, double z) =>
            [
                matrix[0] * x + matrix[1] * y + matrix[2] * z + matrix[3],
                matrix[4] * x + matrix[5] * y + matrix[6] * z + matrix[7],
                matrix[8] * x + matrix[9] * y + matrix[10] * z + matrix[11]
            ];
    }

    [Theory]
    [InlineData("<MachineStateParameters>", "<MachineStateParameters ID='Other'>")]
    [InlineData("<AxisBPos>", "<SCType ID='AxisBPos'/><AxisBPos>")]
    [InlineData("</AxisBPos>", "<SCType ID='InitialValue'/></AxisBPos>")]
    public async Task AuditXmlAxisRejectsAmbiguousPose(string original, string replacement)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml.Replace(original, replacement));
        await Reject("SWISS_CONTACT_LAYOUT",
            () => OsdTools.AuditMachineFiles(path, digest, ["AxisX1", "AxisB"], swissHeadDeg: 90));
    }

    [Fact]
    public async Task AuditXmlAxisReportsRawParametersForAxesWithoutImages()
    {
        if (!OperatingSystem.IsWindows()) return;
        string[] axes = ["X1", "Y1", "Z1", "C1", "X2", "Y2", "Z2", "C2", "B"];
        const string c2 = "<AxisC2Pos ID='AxisC2Pos'><Min ID='Min' DefaultValue='12.125'/>" +
            "<Max DefaultValue='-3.5'/><InitialValue DefaultValue='45.25'/></AxisC2Pos>";
        string xml = Xml.Replace("</MachineStateParameters>", c2 + "</MachineStateParameters>");
        string changedXml = xml.Replace("12.125", "-150.125").Replace("-3.5", "1.25")
            .Replace("45.25", "-.0625");

        var original = (await AuditSwiss(xml, 90)).GetProperty("swissHead").GetProperty("xmlAxisParameters");
        var changed = (await AuditSwiss(changedXml, 90)).GetProperty("swissHead").GetProperty("xmlAxisParameters");
        Assert.Equal(axes, original.EnumerateArray().Select(axis => axis.GetProperty("axis").GetString()).ToArray());
        Assert.Equal(axes.Length, changed.GetArrayLength());
        for (int i = 0; i < 7; i++) AssertXmlAxisUnavailable(original[i], "missing");
        AssertXmlAxisValues(original[7], 12.125, -3.5, 45.25);
        Assert.True(original[7].GetProperty("reversedLimits").GetBoolean());
        AssertXmlAxisValues(changed[7], -150.125, 1.25, -0.0625);
        Assert.False(changed[7].TryGetProperty("reversedLimits", out _));
        AssertXmlAxisValues(original[8], 0, 90, 0);
        Assert.False(original[8].TryGetProperty("reversedLimits", out _));
        for (int i = 0; i < axes.Length; i++)
        {
            Assert.Equal(axes[i], changed[i].GetProperty("axis").GetString());
            if (i != 7) Assert.Equal(original[i].GetRawText(), changed[i].GetRawText());
        }

        var (path, digest) = WriteOsdOnlyAudit(Xml);
        string[] required = ["AxisX1", "AxisB"];
        var ordinary = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest, required));
        var (changedPath, changedDigest) = WriteOsdOnlyAudit(changedXml);
        var ordinaryChanged = JsonSerializer.Deserialize<JsonElement>(
            await OsdTools.AuditMachineFiles(changedPath, changedDigest, required));
        Assert.False(ordinaryChanged.TryGetProperty("swissHead", out _));
        Assert.False(ordinaryChanged.TryGetProperty("xmlAxisParameters", out _));
        Assert.Equal(ordinary.EnumerateObject().Select(property => property.Name),
            ordinaryChanged.EnumerateObject().Select(property => property.Name));
        Assert.Equal(changedDigest, ordinaryChanged.GetProperty("sourceSha256").GetString());
        foreach (var property in ordinary.EnumerateObject())
            if (property.Name != "sourceSha256")
                Assert.Equal(property.Value.GetRawText(), ordinaryChanged.GetProperty(property.Name).GetRawText());
    }

    [Theory]
    [InlineData("<Wrapper><AxisC2Pos/></Wrapper>", "missing")]
    [InlineData("<AxisC2Pos><Min DefaultValue='1'/><Wrapper><Max DefaultValue='2'/></Wrapper><InitialValue DefaultValue='0'/></AxisC2Pos>", "incomplete")]
    [InlineData("<AxisC2Pos><Min DefaultValue='bad'/><Max DefaultValue='2'/><InitialValue DefaultValue='0'/></AxisC2Pos>", "invalid")]
    [InlineData("<AxisC2Pos><Min DefaultValue='1'/><Max DefaultValue='NaN'/><InitialValue DefaultValue='0'/></AxisC2Pos>", "invalid")]
    [InlineData("<AxisC2Pos><Min DefaultValue='1'/><Max DefaultValue='2'/><InitialValue DefaultValue='1e309'/></AxisC2Pos>", "invalid")]
    [InlineData("<AxisC2Pos/><AxisC2Pos/>", "ambiguous")]
    [InlineData("<AxisC2Pos ID='Other'/>", "ambiguous")]
    [InlineData("<SCType ID='AxisC2Pos'/>", "ambiguous")]
    [InlineData("<AxisC2Pos><Min/><Min/></AxisC2Pos>", "ambiguous")]
    [InlineData("<AxisC2Pos><Min ID='Max'/></AxisC2Pos>", "ambiguous")]
    [InlineData("<AxisC2Pos><SCType ID='Min'/></AxisC2Pos>", "ambiguous")]
    public async Task AuditXmlAxisReportsUnavailableParametersWithNullValues(string parameters, string status)
    {
        if (!OperatingSystem.IsWindows()) return;
        string xml = Xml.Replace("</MachineStateParameters>", parameters + "</MachineStateParameters>");
        var axes = (await AuditSwiss(xml, 0)).GetProperty("swissHead").GetProperty("xmlAxisParameters");
        Assert.Equal("C2", axes[7].GetProperty("axis").GetString());
        AssertXmlAxisUnavailable(axes[7], status);
        AssertXmlAxisValues(axes[8], 0, 90, 0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<AxisY2Pos><Min DefaultValue='-10'/><Max DefaultValue='50'/><InitialValue DefaultValue='5'/></AxisY2Pos>")]
    public async Task AuditXmlAxisReportsExplicitlyDisabledAxesWithoutChangingNumericComparison(string y2Parameters)
    {
        if (!OperatingSystem.IsWindows()) return;
        const string flag = "<Enabled DefaultValue='False'/>";
        string[] disabled = ["X1", "Y1", "Z1", "X2", "Z2"];
        string parameters = string.Concat(disabled.Concat(["C1", "C2"]).Select(axis =>
            $"<Axis{axis}Pos>{flag}<Min DefaultValue='-10'/><Max DefaultValue='50'/>" +
            $"<InitialValue DefaultValue='5'/></Axis{axis}Pos>"));
        string xml = Xml.Replace("</AxisBPos>", flag + "</AxisBPos>")
            .Replace("</MachineDimensions>", "<Y2Axis DefaultValue='False'/></MachineDimensions>")
            .Replace("</MachineStateParameters>", parameters + y2Parameters + "</MachineStateParameters>");
        const string expectedX1 = """
            {"role":"X1","parentRole":"Y1","axis":"X1","connection":"Linear","directionInBaseAtHome":[1,0,0],
             "units":"mm","min":-10,"max":50,"home":5,"limitsEnabled":true,"control":"Continues"}
            """;

        var audit = await AuditSwiss(xml, 90, XmlAxisSpec(expectedX1));
        var axes = audit.GetProperty("swissHead").GetProperty("xmlAxisParameters").EnumerateArray()
            .ToDictionary(row => row.GetProperty("axis").GetString()!);
        foreach (string axis in disabled.Concat(["Y2"]))
            Assert.True(axes[axis].GetProperty("explicitlyDisabled").GetBoolean());
        foreach (string axis in new[] { "C1", "C2", "B" })
            Assert.False(axes[axis].TryGetProperty("explicitlyDisabled", out _));
        foreach (string axis in disabled.Concat(["C1", "C2"]))
            AssertXmlAxisValues(axes[axis], -10, 50, 5);
        AssertXmlAxisValues(axes["B"], 0, 90, 0);
        if (y2Parameters.Length == 0)
            AssertXmlAxisUnavailable(axes["Y2"], "missing");
        else
            AssertXmlAxisValues(axes["Y2"], -10, 50, 5);
        Assert.True(audit.GetProperty("xmlAxisComparison").GetProperty("matches").GetBoolean());
        Assert.False(audit.GetProperty("branchActivityChecked").GetBoolean());
        Assert.False(audit.GetProperty("complete").GetBoolean());
    }

    [Fact]
    public async Task AuditXmlAxisDisabledY2WithEmptyBlockHasNoImplicitTravel()
    {
        if (!OperatingSystem.IsWindows()) return;
        string xml = Xml.Replace("</MachineDimensions>", "<Y2Axis DefaultValue='False'/></MachineDimensions>")
            .Replace("</MachineStateParameters>", "<AxisY2Pos/></MachineStateParameters>");
        const string expected = """
            {"role":"Y2","parentRole":"Base","axis":"Y2","connection":"Linear","directionInBaseAtHome":[1,0,0],
             "units":"mm","min":0,"max":1000,"home":0,"limitsEnabled":true,"control":"Continues"}
            """;
        var audit = await AuditSwiss(xml, 0, XmlAxisSpec(expected));
        var y2 = audit.GetProperty("swissHead").GetProperty("xmlAxisParameters").EnumerateArray()
            .Single(row => row.GetProperty("axis").GetString() == "Y2");
        Assert.True(y2.GetProperty("explicitlyDisabled").GetBoolean());
        AssertXmlAxisUnavailable(y2, "incomplete");
        var comparison = audit.GetProperty("xmlAxisComparison");
        Assert.False(comparison.GetProperty("matches").GetBoolean());
        Assert.Equal(0, comparison.GetProperty("comparedFields").GetInt32());
        var unresolved = Assert.Single(comparison.GetProperty("unresolved").EnumerateArray());
        Assert.Equal("Y2", unresolved.GetProperty("axis").GetString());
        Assert.Equal("incomplete", unresolved.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("<SCType ID='MachineDimensions'/>", false)]
    public async Task AuditXmlAxisReadsOnlyUnambiguousY2SwitchWithoutExpectations(string sibling, bool disabled)
    {
        if (!OperatingSystem.IsWindows()) return;
        string xml = Xml.Replace("</MachineDimensions>",
            "<Y2Axis ID='Y2Axis' DefaultValue='False'/></MachineDimensions>" + sibling);
        var (path, digest) = WriteOsdOnlyAudit(xml);
        var audit = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(
            path, digest, ["AxisX1", "AxisB"], swissHeadAnglesDeg: [0, 90]));
        Assert.False(audit.TryGetProperty("xmlAxisComparison", out _));
        foreach (var head in audit.GetProperty("swissHeads").EnumerateArray())
        {
            var y2 = head.GetProperty("xmlAxisParameters").EnumerateArray()
                .Single(row => row.GetProperty("axis").GetString() == "Y2");
            AssertXmlAxisUnavailable(y2, "missing");
            Assert.Equal(disabled, y2.TryGetProperty("explicitlyDisabled", out var flag));
            if (disabled) Assert.True(flag.GetBoolean());
        }
    }

    [Theory]
    [InlineData("<AxisX1Pos/>", "")]
    [InlineData("<AxisX1Pos><Enabled DefaultValue='True'/></AxisX1Pos>", "<Y2Axis DefaultValue='True'/>")]
    [InlineData("<AxisX1Pos><Enabled DefaultValue='false'/></AxisX1Pos>", "<Y2Axis DefaultValue='false'/>")]
    [InlineData("<AxisX1Pos><enabled DefaultValue='False'/></AxisX1Pos>", "<y2Axis DefaultValue='False'/>")]
    [InlineData("<AxisX1Pos><Wrapper><Enabled DefaultValue='False'/></Wrapper></AxisX1Pos>", "<Wrapper><Y2Axis DefaultValue='False'/></Wrapper>")]
    [InlineData("<Wrapper><AxisX1Pos><Enabled DefaultValue='False'/></AxisX1Pos></Wrapper>", "")]
    [InlineData("<AxisX1Pos><Enabled DefaultValue='False'/><Enabled DefaultValue='False'/></AxisX1Pos>", "<Y2Axis DefaultValue='False'/><Y2Axis DefaultValue='False'/>")]
    [InlineData("<AxisX1Pos><Enabled ID='Other' DefaultValue='False'/></AxisX1Pos>", "<Y2Axis ID='Other' DefaultValue='False'/>")]
    [InlineData("<AxisX1Pos><Enabled DefaultValue='False'/><SCType ID='Enabled'/></AxisX1Pos>", "<Y2Axis DefaultValue='False'/><SCType ID='Y2Axis'/>")]
    [InlineData("<AxisX1Pos ID='Other'><Enabled DefaultValue='False'/></AxisX1Pos>", "")]
    [InlineData("<AxisX1Pos><Enabled DefaultValue='False'/></AxisX1Pos><SCType ID='AxisX1Pos'/>", "")]
    [InlineData("<AxisX1Pos><Enabled DefaultValue='False'/></AxisX1Pos><AxisX1Pos/>", "")]
    public async Task AuditXmlAxisOmitsExplicitlyDisabledWithoutExactUniqueFlag(string parameters, string dimensions)
    {
        if (!OperatingSystem.IsWindows()) return;
        const string y2Position = "<AxisY2Pos><Enabled DefaultValue='False'/></AxisY2Pos>";
        string xml = Xml.Replace("</MachineStateParameters>", parameters + y2Position + "</MachineStateParameters>")
            .Replace("</MachineDimensions>", dimensions + "</MachineDimensions>");
        var axes = (await AuditSwiss(xml, 90)).GetProperty("swissHead").GetProperty("xmlAxisParameters");
        Assert.All(axes.EnumerateArray(), row => Assert.False(row.TryGetProperty("explicitlyDisabled", out _)));
    }

    private const string ExpectedXmlAxis = """
        {"role":"Head","parentRole":"Base","axis":"B","connection":"Rotary","directionInBaseAtHome":[0,0,-1],"units":"deg","min":0,"max":90,"limitsEnabled":false,"control":"Continues","design":45}
        """;

    [Theory]
    [InlineData("", 2)]
    [InlineData(",\"home\":-12.5", 3)]
    public async Task AuditXmlAxisComparisonMatchesByAxisAndChecksOptionalHome(string home, int fieldCount)
    {
        if (!OperatingSystem.IsWindows()) return;
        const string c2 = "<AxisC2Pos><Min DefaultValue='-90'/><Max DefaultValue='90'/>" +
            "<InitialValue DefaultValue='-12.5'/></AxisC2Pos>";
        string xml = Xml.Replace("</MachineStateParameters>", c2 + "</MachineStateParameters>");
        string row = ExpectedXmlAxis.Replace("\"axis\":\"B\"", "\"axis\":\"C2\"").Replace("\"min\":0", "\"min\":-90");
        var audit = await AuditSwiss(xml, 90, XmlAxisSpec(row[..^1] + home + "}"));
        var comparison = audit.GetProperty("xmlAxisComparison");
        Assert.True(comparison.GetProperty("matches").GetBoolean());
        Assert.Equal(1, comparison.GetProperty("expectedCount").GetInt32());
        Assert.Equal(1, comparison.GetProperty("comparedCount").GetInt32());
        Assert.Equal(fieldCount, comparison.GetProperty("comparedFields").GetInt32());
        Assert.False(comparison.GetProperty("kinematicsChecked").GetBoolean());
        Assert.False(comparison.GetProperty("unitsChecked").GetBoolean());
        Assert.Empty(comparison.GetProperty("differences").EnumerateArray());
        Assert.Empty(comparison.GetProperty("unresolved").EnumerateArray());
    }

    [Fact]
    public async Task AuditXmlAxisComparisonChecksHomeOnlyForRequestedRows()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string c2 = "<AxisC2Pos><Min DefaultValue='-180'/><Max DefaultValue='180'/>" +
            "<InitialValue DefaultValue='2.5'/></AxisC2Pos>";
        var xml = Xml.Replace("</MachineStateParameters>", c2 + "</MachineStateParameters>");
        var spec = XmlAxisSpec(ExpectedXmlAxis, """
            {"role":"C2","parentRole":"Z2","axis":"C2","connection":"Rotary","directionInBaseAtHome":[0,0,-1],
             "units":"deg","min":-180,"max":180,"home":2.5,"limitsEnabled":true,"control":"Continues"}
            """);
        var comparison = (await AuditSwiss(xml, 90, spec)).GetProperty("xmlAxisComparison");
        Assert.True(comparison.GetProperty("matches").GetBoolean());
        Assert.Equal(5, comparison.GetProperty("comparedFields").GetInt32());
    }

    [Fact]
    public async Task AuditXmlAxisComparisonChecksEnabledLimitsEvenWithMissingOrMatchingHome()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string extra = """
            <AxisX1Pos><Min DefaultValue="0"/><Max DefaultValue="1000"/><InitialValue DefaultValue="1001"/></AxisX1Pos>
            <AxisY1Pos><Min DefaultValue="0"/><Max DefaultValue="1000"/><InitialValue DefaultValue="-0.25"/></AxisY1Pos>
            """;
        string xml = Xml.Replace("</MachineStateParameters>", extra + "</MachineStateParameters>");
        const string x = """
            {"role":"X1","parentRole":"Y1","axis":"X1","connection":"Linear","directionInBaseAtHome":[1,0,0],
             "units":"mm","min":0,"max":1000,"limitsEnabled":true,"control":"Continues"}
            """;
        const string y = """
            {"role":"Y1","parentRole":"Base","axis":"Y1","connection":"Linear","directionInBaseAtHome":[0,1,0],
             "units":"mm","min":0,"max":1000,"home":-0.25,"limitsEnabled":true,"control":"Continues"}
            """;
        var audit = await AuditSwiss(xml, 52, XmlAxisSpec(x, y));
        var comparison = audit.GetProperty("xmlAxisComparison");
        Assert.False(comparison.GetProperty("matches").GetBoolean());
        Assert.Equal(5, comparison.GetProperty("comparedFields").GetInt32());
        Assert.Empty(comparison.GetProperty("unresolved").EnumerateArray());
        var differences = comparison.GetProperty("differences").EnumerateArray()
            .ToDictionary(item => item.GetProperty("axis").GetString()!);
        Assert.Equal(2, differences.Count);
        foreach (var (axis, field, limit, value) in new[]
                 { ("X1", "initialAboveMax", 1000, 1001d), ("Y1", "initialBelowMin", 0, -0.25) })
        {
            Assert.Equal(field, differences[axis].GetProperty("field").GetString());
            Assert.Equal(limit, differences[axis].GetProperty("expected").GetDouble());
            Assert.Equal(value, differences[axis].GetProperty("actual").GetDouble());
        }
        var head = audit.GetProperty("swissHead");
        AssertXmlAxisValues(head.GetProperty("xmlAxisParameters")[0], 0, 1000, 1001);
        AssertXmlAxisValues(head.GetProperty("xmlAxisParameters")[1], 0, 1000, -0.25);
        var disabled = await AuditSwiss(xml, 52, XmlAxisSpec(x.Replace("true", "false"), y.Replace("true", "false")));
        Assert.True(disabled.GetProperty("xmlAxisComparison").GetProperty("matches").GetBoolean());
        Assert.True(JsonElement.DeepEquals(head, disabled.GetProperty("swissHead")));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("90")]
    public async Task AuditXmlAxisComparisonUsesInclusiveInitialLimitsAndNotPreviewAngle(string initial)
    {
        if (!OperatingSystem.IsWindows()) return;
        var xml = Xml.Replace("<InitialValue DefaultValue=\"0\"", $"<InitialValue DefaultValue=\"{initial}\"");
        var row = ExpectedXmlAxis.Replace("false", "true");
        var audit = await AuditSwiss(xml, 52, XmlAxisSpec(row));
        Assert.True(audit.GetProperty("xmlAxisComparison").GetProperty("matches").GetBoolean());
        var narrow = await AuditSwiss(xml, 52, XmlAxisSpec(row.Replace("\"min\":0", "\"min\":5")
            .Replace("\"max\":90", "\"max\":85")));
        var comparison = narrow.GetProperty("xmlAxisComparison");
        Assert.Equal(2, comparison.GetProperty("comparedFields").GetInt32());
        Assert.Equal(initial == "0" ? "initialBelowMin" : "initialAboveMax",
            comparison.GetProperty("differences")[2].GetProperty("field").GetString());
    }

    [Fact]
    public async Task AuditXmlAxisComparisonReportsDifferencesWithoutChangingAuditOrPose()
    {
        if (!OperatingSystem.IsWindows()) return;
        var original = await AuditSwiss(Xml, 90);
        Assert.False(original.TryGetProperty("xmlAxisComparison", out _));
        var changed = ExpectedXmlAxis.Replace("\"min\":0", "\"min\":-1")
            .Replace("\"max\":90", "\"max\":95");
        var audit = await AuditSwiss(Xml, 90, XmlAxisSpec(changed[..^1] + ",\"home\":5}"));
        foreach (string field in new[] { "complete", "swissHead" })
            Assert.True(JsonElement.DeepEquals(original.GetProperty(field), audit.GetProperty(field)));

        var comparison = audit.GetProperty("xmlAxisComparison");
        Assert.False(comparison.GetProperty("matches").GetBoolean());
        Assert.Equal(1, comparison.GetProperty("expectedCount").GetInt32());
        Assert.Equal(1, comparison.GetProperty("comparedCount").GetInt32());
        Assert.Equal(3, comparison.GetProperty("comparedFields").GetInt32());
        Assert.Empty(comparison.GetProperty("unresolved").EnumerateArray());
        var differences = comparison.GetProperty("differences").EnumerateArray()
            .ToDictionary(item => item.GetProperty("field").GetString()!);
        Assert.Equal(3, differences.Count);
        foreach (var (field, expected, actual) in new[] { ("min", -1, 0), ("max", 95, 90), ("home", 5, 0) })
        {
            var difference = differences[field];
            Assert.Equal("B", difference.GetProperty("axis").GetString());
            Assert.Equal(expected, difference.GetProperty("expected").GetDouble());
            Assert.Equal(actual, difference.GetProperty("actual").GetDouble());
        }
    }

    [Theory]
    [InlineData("b", "", "unsupported")]
    [InlineData("C2", "", "missing")]
    [InlineData("C2", "<AxisC2Pos ID='Other'/>", "ambiguous")]
    [InlineData("C2", "<AxisC2Pos><Min DefaultValue='bad'/><Max DefaultValue='90'/><InitialValue DefaultValue='0'/></AxisC2Pos>", "invalid")]
    [InlineData("C2", "<AxisC2Pos><Max DefaultValue='90'/><InitialValue DefaultValue='0'/></AxisC2Pos>", "incomplete")]
    public async Task AuditXmlAxisComparisonReportsUnresolvedAxes(string axis, string parameters, string status)
    {
        if (!OperatingSystem.IsWindows()) return;
        string xml = Xml.Replace("</MachineStateParameters>", parameters + "</MachineStateParameters>");
        string unresolvedRow = ExpectedXmlAxis.Replace("\"axis\":\"B\"", $"\"axis\":\"{axis}\"")
            .Replace("\"role\":\"Head\"", "\"role\":\"Other\"");
        var audit = await AuditSwiss(xml, 90, XmlAxisSpec(ExpectedXmlAxis, unresolvedRow));
        var comparison = audit.GetProperty("xmlAxisComparison");
        Assert.False(comparison.GetProperty("matches").GetBoolean());
        Assert.Equal(2, comparison.GetProperty("expectedCount").GetInt32());
        Assert.Equal(1, comparison.GetProperty("comparedCount").GetInt32());
        Assert.Equal(2, comparison.GetProperty("comparedFields").GetInt32());
        Assert.Empty(comparison.GetProperty("differences").EnumerateArray());
        var unresolved = Assert.Single(comparison.GetProperty("unresolved").EnumerateArray());
        Assert.Equal(axis, unresolved.GetProperty("axis").GetString());
        Assert.Equal(status, unresolved.GetProperty("status").GetString());
    }

    [Fact]
    public async Task AuditXmlAxisComparisonRejectsInvalidRequests()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml);
        string[] required = ["AxisX1", "AxisB"];
        await Reject("SWISS_HEAD_ANGLE_REQUIRED", () => OsdTools.AuditMachineFiles(path, digest, required,
            expectedAxes: XmlAxisSpec(ExpectedXmlAxis)));
        await Reject("SWISS_EXPECTED_AXES_INVALID", () => OsdTools.AuditMachineFiles(path, digest, required,
            swissHeadDeg: 90, expectedAxes: XmlAxisSpec(ExpectedXmlAxis,
                ExpectedXmlAxis.Replace("\"role\":\"Head\"", "\"role\":\"Other\""))));
        await Reject("SWISS_EXPECTED_AXES_INVALID", () => OsdTools.AuditMachineFiles(path, digest, required,
            swissHeadDeg: 90, expectedAxes: XmlAxisSpec(ExpectedXmlAxis.Replace("\"min\":0", "\"min\":91"))));
    }

    private static JsonElement XmlAxisSpec(params string[] rows) =>
        JsonSerializer.Deserialize<JsonElement>($"[{string.Join(",", rows)}]");

    private static void AssertXmlAxisUnavailable(JsonElement axis, string status)
    {
        Assert.Equal(status, axis.GetProperty("status").GetString());
        Assert.False(axis.TryGetProperty("reversedLimits", out _));
        foreach (string field in new[] { "min", "max", "initialValue" })
            Assert.Equal(JsonValueKind.Null, axis.GetProperty(field).ValueKind);
    }

    private static void AssertXmlAxisValues(JsonElement axis, double min, double max, double initialValue)
    {
        Assert.Equal("ok", axis.GetProperty("status").GetString());
        Assert.Equal(min, axis.GetProperty("min").GetDouble());
        Assert.Equal(max, axis.GetProperty("max").GetDouble());
        Assert.Equal(initialValue, axis.GetProperty("initialValue").GetDouble());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(52, 15)]
    public async Task ReportsLargestSwissSurfaceProjectionGap(double effectiveDeg, double designDeg)
    {
        if (!OperatingSystem.IsWindows()) return;
        var xml = Xml.Replace("</AxisBPos>", FormattableString.Invariant(
            $"<DesignTimeValue DefaultValue=\"{designDeg}\"/></AxisBPos>"));
        var (path, digest) = WriteOsdOnlyAudit(xml);
        var audit = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            ["AxisX1", "AxisB"], swissHeadDeg: effectiveDeg + designDeg));
        var separation = audit.GetProperty("swissHead").GetProperty("surfaceSeparation");

        double radians = effectiveDeg * Math.PI / 180;
        double sin = Math.Sin(radians), cos = Math.Cos(radians);
        Assert.Equal("separated", separation.GetProperty("status").GetString());
        Assert.Equal(15 * cos - 5 * sin - 5, separation.GetProperty("gapMm").GetDouble(), 8);
        EqualValues([0, sin, -cos], separation.GetProperty("normalInX1").Deserialize<double[]>()!);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1e-10)]
    public async Task SurfaceProjectionIsInconclusiveAtOrWithinToleranceOfContact(double belowTouchRadians)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml);
        double angle = (2 * Math.Atan(0.5) - belowTouchRadians) * 180 / Math.PI;
        var audit = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            ["AxisX1", "AxisB"], swissHeadDeg: angle));
        AssertInconclusiveSeparation(audit.GetProperty("swissHead").GetProperty("surfaceSeparation"));
    }

    private static void AssertInconclusiveSeparation(JsonElement separation)
    {
        Assert.Equal("inconclusive", separation.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, separation.GetProperty("gapMm").ValueKind);
        Assert.Equal(JsonValueKind.Null, separation.GetProperty("normalInX1").ValueKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MeasuresSwissHeadBoundsFromSurfaceVertices(bool includeDistantSnap)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml);
        OsdMesh tetrahedron = new([[0,0,0],[10,0,0],[0,10,0],[0,0,10]],
            [[0,2,1],[0,1,3],[0,3,2],[1,2,3]]);
        WriteOsd("b", B, tetrahedron);
        if (includeDistantSnap)
        {
            foreach (string image in new[] { "x.osd", "b.osd" })
            {
                using var writer = new BinaryWriter(File.Open(Path.Combine(root.FullName, image),
                    FileMode.Append, FileAccess.Write));
                writer.Write((byte)8);
                foreach (double value in new[] { 1000.0, 1000, 1000, 0, 1, 0 })
                    writer.Write(value);
            }
        }

        var audit = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            ["AxisX1", "AxisB"], swissHeadDeg: 45));
        var head = audit.GetProperty("swissHead");
        Assert.Equal(includeDistantSnap ? 1 : 0, head.GetProperty("fixedSnaps").GetProperty("snapCount").GetInt32());
        Assert.Equal(includeDistantSnap ? 1 : 0, head.GetProperty("rotatingSnaps").GetProperty("snapCount").GetInt32());
        EqualBounds(head.GetProperty("fixedBoundsMm"), [12.5,-30.25,52.75], [22.5,-20.25,62.75]);

        // No tetrahedron vertex has both Y=10 and Z=10, so the maximum rotated Z
        // uses 19 / sqrt(2). A corner of the local box would yield 29 / sqrt(2).
        double scale = 1 / Math.Sqrt(2);
        EqualBounds(head.GetProperty("rotatingBoundsMm"),
            [12.5,-25.25 + 9 * scale,37.75 + 9 * scale],
            [22.5,-25.25 + 29 * scale,37.75 + 19 * scale]);
    }

    [Fact]
    public async Task AuditBatchMatchesSinglePosesInRequestedOrder()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml.Replace("b.osd", "x.osd"));
        string[] required = ["AxisX1", "AxisB"];
        double[] angles = [45, 0, 90, 37];
        var audit = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            required, swissHeadAnglesDeg: angles));

        Assert.False(audit.TryGetProperty("swissHead", out _));
        Assert.Equal(new FileInfo(Path.Combine(root.FullName, "x.osd")).Length,
            audit.GetProperty("uniqueBytes").GetInt64());
        var heads = audit.GetProperty("swissHeads");
        Assert.Equal(angles, heads.EnumerateArray().Select(head => head.GetProperty("angleDeg").GetDouble()));
        for (int i = 0; i < angles.Length; i++)
        {
            var single = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
                required, swissHeadDeg: angles[i]));
            Assert.Equal(single.GetProperty("swissHead").GetRawText(), heads[i].GetRawText());
        }

        EqualBounds(heads[1].GetProperty("fixedBoundsMm"), [12.5,-30.25,52.75], [22.5,-20.25,62.75]);
        EqualBounds(heads[1].GetProperty("rotatingBoundsMm"), [65.25,-55.5,15.25], [75.25,-45.5,25.25]);
    }

    [Fact]
    public async Task AuditBatchWithOneAngleKeepsArrayAndComparesExpectedAxes()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml);
        string[] required = ["AxisX1", "AxisB"];
        var expectedAxes = XmlAxisSpec(ExpectedXmlAxis);
        var audit = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            required, expectedAxes: expectedAxes, swissHeadAnglesDeg: [90]));
        var single = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            required, swissHeadDeg: 90, expectedAxes: expectedAxes));

        Assert.False(audit.TryGetProperty("swissHead", out _));
        var head = Assert.Single(audit.GetProperty("swissHeads").EnumerateArray());
        Assert.Equal(single.GetProperty("swissHead").GetRawText(), head.GetRawText());
        var comparison = audit.GetProperty("xmlAxisComparison");
        Assert.Equal(1, comparison.GetProperty("expectedCount").GetInt32());
        Assert.Equal(single.GetProperty("xmlAxisComparison").GetRawText(), comparison.GetRawText());
    }

    [Fact]
    public async Task ProjectsSharedHeadImageInBothFrames()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml.Replace("b.osd", "x.osd"));
        var audit = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            ["AxisX1", "AxisB"], swissHeadDeg: 0));
        var head = audit.GetProperty("swissHead");
        EqualBounds(head.GetProperty("fixedBoundsMm"), [12.5,-30.25,52.75], [22.5,-20.25,62.75]);
        EqualBounds(head.GetProperty("rotatingBoundsMm"), [65.25,-55.5,15.25], [75.25,-45.5,25.25]);
        var separation = head.GetProperty("surfaceSeparation");
        Assert.Equal(42.75, separation.GetProperty("gapMm").GetDouble(), 8);
        EqualValues([1,0,0], separation.GetProperty("normalInX1").Deserialize<double[]>()!);
    }

    [Fact]
    public async Task DegenerateMovingImageHasNoSeparationEvenWithVertexBounds()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml);
        var image = Path.Combine(root.FullName, "b.osd");
        var data = File.ReadAllBytes(image);
        OsdExchange.Read(data, default, out int offset);
        data.AsSpan(offset + 1, 12 * sizeof(double)).Clear();
        File.WriteAllBytes(image, data);
        var audit = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            ["AxisX1", "AxisB"], swissHeadDeg: 0));
        Assert.Equal("no_surface", audit.GetProperty("links")[1].GetProperty("osd").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, audit.GetProperty("swissHead").GetProperty("surfaceSeparation").ValueKind);
    }

    [Theory]
    [InlineData(90, -20.5, 28.5, -1, 0)]
    [InlineData(0, -34.5, 33, 0, -1)]
    public async Task AuditsBothHolderMatricesInX1(double angle, double y, double z, double negativeCos, double sin)
    {
        if (!OperatingSystem.IsWindows()) return;
        var report = await AuditSwiss(SwissPairWithHolders(), angle);
        var head = report.GetProperty("swissHead");
        Assert.Equal("X1", head.GetProperty("frame").GetString());
        var holders = head.GetProperty("holders");
        EqualValues([0, 0, 1, 21.5, -1, 0, 0, -6.25, 0, -1, 0, 8.75, 0, 0, 0, 1],
            holders.GetProperty("lathe7").Deserialize<double[]>()!);
        EqualValues([0, -1, 0, 9.5, negativeCos, 0, sin, y, -sin, 0, negativeCos, z, 0, 0, 0, 1],
            holders.GetProperty("axial11").Deserialize<double[]>()!);
    }

    [Theory]
    [InlineData("<N DefaultValue=\"7\"/><Enabled DefaultValue=\"True\"/>",
        "<N DefaultValue=\"7\"/><Enabled DefaultValue=\"False\"/>")]
    [InlineData("<N DefaultValue=\"7\"/>", "<N DefaultValue=\"7\"/><N DefaultValue=\"7\"/>")]
    [InlineData("<Z DefaultValue=\"8.75\"/>", "")]
    [InlineData("<N DefaultValue=\"11\"/>", "<N DefaultValue=\"12\"/>")]
    [InlineData("<Y DefaultValue=\"4,75\"/>", "<Y DefaultValue=\"bad\"/>")]
    [InlineData("<MainAxialTools/>", "<OtherAxialTools/>")]
    [InlineData("<ODTurnTools/>", "<ODTurnTools><Matrix/></ODTurnTools>")]
    [InlineData("<Tool2><Enabled DefaultValue=\"False\"/>", "<Tool2><Enabled DefaultValue=\"True\"/>")]
    [InlineData("<X DefaultValue=\"-3\"/>", "<X DefaultValue=\"NaN\"/>")]
    [InlineData("<X DefaultValue=\"-3\"/>", "<X DefaultValue=\"1e309\"/>")]
    [InlineData("<OffsetX DefaultValue=\"0\"/>", "<OffsetX DefaultValue=\"0.1\"/>")]
    public async Task UnsupportedHolderSetupLeavesSurfaceAuditIntact(string original, string replacement)
    {
        if (!OperatingSystem.IsWindows()) return;
        var invalid = await AuditSwiss(SwissPairWithHolders().Replace(original, replacement), 0);
        var legacy = await AuditSwiss(SwissDesignAtNinety, 0);
        Assert.False(invalid.GetProperty("complete").GetBoolean());
        Assert.Equal(legacy.GetProperty("swissHead").GetRawText(), invalid.GetProperty("swissHead").GetRawText());
        var head = invalid.GetProperty("swissHead");
        Assert.Equal(JsonValueKind.Array, head.GetProperty("fixedBoundsMm").ValueKind);
        Assert.Equal(JsonValueKind.Array, head.GetProperty("rotatingBoundsMm").ValueKind);
        Assert.Equal(JsonValueKind.Null, head.GetProperty("holders").ValueKind);
    }

    [Fact]
    public async Task ComparesPinnedHolderSnapsInEachPoseWithASharedOsd()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest, pins) = WriteHolderSnapAudit();
        var selection = HolderSnapSelection(8);
        string[] required = ["AxisX1", "AxisB"];

        var report = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            required, expectedImages: pins, swissHeadAnglesDeg: [90, 0], swissHolderSnaps: selection));
        Assert.True(report.GetProperty("imageComparison").GetProperty("matches").GetBoolean());
        var heads = report.GetProperty("swissHeads");
        Assert.Equal(2, heads.GetArrayLength());
        Assert.Equal(90, heads[0].GetProperty("angleDeg").GetDouble());
        Assert.Equal(0, heads[1].GetProperty("angleDeg").GetDouble());
        foreach (var head in heads.EnumerateArray())
        {
            CheckSnapLimit(head.GetProperty("rotatingSnaps"), 9, 8);
            AssertHolderSnap(head, "lathe7", "AxisX1", 0,
                [21.5, -6.25, 8.75], [21.5, -6.25, 8.75], [0, 0, 0]);
        }

        // The shared image places point 8 at (14.5, -27.25, 56.75) in B.
        // B's design frame maps it to the pivot-relative (56.75, -27.25, -14.5).
        // A -90° turn around X takes the last two components to (-14.5, 27.25).
        AssertHolderSnap(heads[0], "axial11", "AxisB", 8,
            [69.25, -52.5, 23.25], [9.5, -20.5, 28.5], [-59.75, 32, 5.25]);
        AssertHolderSnap(heads[1], "axial11", "AxisB", 8,
            [69.25, -39.75, 65], [9.5, -34.5, 33], [-59.75, 5.25, -32]);

        var single = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            required, swissHeadDeg: 90, expectedImages: pins, swissHolderSnaps: selection)).GetProperty("swissHead");
        Assert.True(JsonElement.DeepEquals(heads[0].GetProperty("holderComparison"),
            single.GetProperty("holderComparison")));
        var legacy = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            required, swissHeadDeg: 90, expectedImages: pins)).GetProperty("swissHead");
        Assert.False(legacy.TryGetProperty("holderComparison", out _));
        foreach (var property in legacy.EnumerateObject())
            Assert.True(JsonElement.DeepEquals(property.Value, single.GetProperty(property.Name)), property.Name);
    }

    [Fact]
    public async Task RejectsHolderSnapRequestsWithoutRequiredPosePinsOrHolderPair()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest, pins) = WriteHolderSnapAudit();
        var selection = HolderSnapSelection(8);
        string[] required = ["AxisX1", "AxisB"];
        await Reject("SWISS_HEAD_ANGLE_REQUIRED", () => OsdTools.AuditMachineFiles(path, digest, required,
            expectedImages: pins, swissHolderSnaps: selection));
        await Reject("SWISS_HOLDER_IMAGES", () => OsdTools.AuditMachineFiles(path, digest, required,
            swissHeadDeg: 90, expectedImages: [pins[0]], swissHolderSnaps: selection));
        await Reject("SWISS_HOLDER_IMAGES", () => OsdTools.AuditMachineFiles(path, digest, required,
            swissHeadDeg: 90, expectedImages: [pins[0], new MachineImagePin("AxisB", new string('0', 64))],
            swissHolderSnaps: selection));

        var (invalidPath, invalidDigest, invalidPins) = WriteHolderSnapAudit(
            SwissPairWithHolders().Replace("""<N DefaultValue="11"/>""", """<N DefaultValue="12"/>"""));
        await Reject("SWISS_HOLDER_LAYOUT", () => OsdTools.AuditMachineFiles(invalidPath, invalidDigest, required,
            swissHeadDeg: 90, expectedImages: invalidPins, swissHolderSnaps: selection));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"lathe7":{"parentId":"AxisX1","index":0}}""")]
    [InlineData("""{"lathe7":{"parentId":"AxisB","index":0},"axial11":{"parentId":"AxisX1","index":8}}""")]
    [InlineData("""{"lathe7":{"parentId":"AxisX1","index":-1},"axial11":{"parentId":"AxisB","index":8}}""")]
    public async Task RejectsInvalidHolderSnapSelection(string json)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest, pins) = WriteHolderSnapAudit();
        await Reject("SWISS_HOLDER_SNAPS", () => OsdTools.AuditMachineFiles(path, digest, ["AxisX1", "AxisB"],
            swissHeadDeg: 90, expectedImages: pins, swissHolderSnaps: JsonSerializer.Deserialize<JsonElement>(json)));
    }

    [Theory]
    [InlineData(1)] // SnapLine
    [InlineData(9)] // Past the last snap
    public async Task RejectsHolderSnapIndexThatDoesNotIdentifyASnapPoint(int index)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest, pins) = WriteHolderSnapAudit();
        await Reject("SWISS_HOLDER_SNAP_SOURCE", () => OsdTools.AuditMachineFiles(path, digest, ["AxisX1", "AxisB"],
            swissHeadDeg: 90, expectedImages: pins, swissHolderSnaps: HolderSnapSelection(index)));
    }

    private (string Path, string Digest, MachineImagePin[] Pins) WriteHolderSnapAudit(string? xml = null)
    {
        string path = Path.Combine(root.FullName, "holders.xml");
        File.WriteAllText(path, (xml ?? SwissPairWithHolders()).Replace("b.osd", "x.osd")
            .Replace("x.ch", "").Replace("b.ch", ""));
        string digest = OsdTools.Hash(File.ReadAllBytes(path));
        WriteOsd("x", X);
        string image = Path.Combine(root.FullName, "x.osd");
        using (var writer = new BinaryWriter(File.Open(image, FileMode.Append, FileAccess.Write)))
        {
            Point(9, 24, -44);
            writer.Write((byte)9);
            foreach (double value in new double[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 })
                writer.Write(value);
            for (int i = 2; i < 8; i++) Point(i, 2, 3);
            Point(2, 3, 4);

            void Point(double x, double y, double z)
            {
                writer.Write((byte)8);
                foreach (double value in new[] { x, y, z, 0, 1, 0 })
                    writer.Write(value);
            }
        }
        string hash = OsdTools.Hash(File.ReadAllBytes(image));
        return (path, digest, [new("AxisX1", hash), new("AxisB", hash)]);
    }

    private static JsonElement HolderSnapSelection(int axialIndex) => JsonSerializer.SerializeToElement(new
    {
        lathe7 = new { parentId = "AxisX1", index = 0 },
        axial11 = new { parentId = "AxisB", index = axialIndex }
    });

    private static void AssertHolderSnap(JsonElement head, string slot, string parentId, int index,
        double[] snap, double[] holder, double[] delta)
    {
        var comparison = head.GetProperty("holderComparison").GetProperty(slot);
        Assert.Equal(parentId, comparison.GetProperty("parentId").GetString());
        Assert.Equal(index, comparison.GetProperty("index").GetInt32());
        EqualValues(snap, comparison.GetProperty("snapInX1Mm").Deserialize<double[]>()!);
        EqualValues(holder, comparison.GetProperty("holderInX1Mm").Deserialize<double[]>()!);
        EqualValues(delta, comparison.GetProperty("deltaInX1Mm").Deserialize<double[]>()!);
        Assert.Equal(Math.Sqrt(delta.Sum(value => value * value)), comparison.GetProperty("distanceMm").GetDouble(), 8);
    }

    [Fact]
    public async Task ComparesBothHeadFilesAndXmlWithTheIndependentPreview()
    {
        if (!OperatingSystem.IsWindows()) return;
        var xml = SwissPairWithHolders();
        var (path, digest) = WriteOsdOnlyAudit(xml);
        string Pin(string name) => OsdTools.Hash(File.ReadAllBytes(Path.Combine(root.FullName, name + ".osd")));
        var reference = JsonSerializer.SerializeToElement(new
        {
            axisX1Sha256 = Pin("x"), axisBSha256 = Pin("b"),
            setup = new
            {
                initialDeg = 0, designDeg = 90, centerInX1Mm = new[] { 12.5, -25.25, 37.75 }, thicknessMm = 10,
                holderPositionsMm = new { lathe7 = new[] { 6.25, -8.75, 21.5 }, axial11 = new[] { -4.75, 3, 9.25 } }
            }
        });
        async Task<JsonElement> Audit() => JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(
            path, digest, ["AxisX1", "AxisB"], swissHeadAnglesDeg: [0, 30, 90], expectedSwissHead: reference,
            expectedImages: [new("AxisX1", Pin("x")), new("AxisB", Pin("b"))]));
        var response = await Audit();
        Assert.False(response.GetProperty("complete").GetBoolean()); // No CH.
        Assert.True(response.GetProperty("headComparison").GetProperty("matches").GetBoolean());
        Assert.Equal(-60, response.GetProperty("swissHeads")[1].GetProperty("effectiveDeg").GetDouble());

        (path, digest) = WriteOsdOnlyAudit(xml.Replace("21,5", "20").Replace("4,75", "4")
            .Replace("12.5", "10").Replace("Thickness DefaultValue=\"10\"", "Thickness DefaultValue=\"9\"")
            .Replace("InitialValue DefaultValue=\"0\"", "InitialValue DefaultValue=\"30\"")
            .Replace("DesignTimeValue DefaultValue=\"90\"", "DesignTimeValue DefaultValue=\"60\""));
        WriteOsd("x", B);
        WriteOsd("b", X);
        response = await Audit();
        Assert.True(response.GetProperty("imageComparison").GetProperty("matches").GetBoolean());
        var comparison = response.GetProperty("headComparison");
        Assert.False(comparison.GetProperty("matches").GetBoolean());
        Assert.Equal(["AxisX1", "AxisB", "initialDeg", "designDeg", "thicknessMm", "centerInX1Mm",
            "lathe7", "axial11"], comparison.GetProperty("differences").EnumerateArray().Select(d => d.GetString()));
    }

    [Theory]
    [InlineData("{}", "SWISS_HEAD_REFERENCE")]
    [InlineData("null", "SWISS_HEAD_REFERENCE")]
    public async Task RejectsInvalidHeadReferenceBeforeReadingFiles(string input, string error)
    {
        var ex = await Assert.ThrowsAsync<McpException>(() => OsdTools.AuditMachineFiles("", "", ["AxisX1"],
            swissHeadDeg: 0, expectedSwissHead: JsonSerializer.Deserialize<JsonElement>(input)));
        Assert.Equal(error, ex.Message);
    }

    private static string SwissPairWithHolders()
    {
        const string neutral = """
            <OffsetX DefaultValue="0"/><OffsetY DefaultValue="0"/><OffsetZ DefaultValue="0"/>
            <Step DefaultValue="0"/>
            """;
        string disabled = string.Concat(Enumerable.Range(2, 8).Select(i =>
            $"""<Tool{i}><Enabled DefaultValue="False"/></Tool{i}>"""));
        return SwissDesignAtNinety.Replace("<AxisB>", """
            <ODTools><ODTurnToolsBlock><ODTurnTools/></ODTurnToolsBlock></ODTools>
            <AxisB><AxialBlock><AxialBlockNode><MainAxialTools/></AxialBlockNode></AxialBlock>
            """)
            .Replace("<AxialTools>", $"""
                <LatheTools>{neutral}<Tool1><N DefaultValue="7"/><Enabled DefaultValue="True"/>
                  <X DefaultValue="21,5"/><Y DefaultValue="-6.25"/><Z DefaultValue="8.75"/>
                </Tool1>{disabled}</LatheTools>
                <AxialTools>{neutral}<StepY DefaultValue="0"/><Tool1><N DefaultValue="11"/><Enabled DefaultValue="True"/>
                  <X DefaultValue="-3"/><Y DefaultValue="4,75"/><Z DefaultValue="-9.25"/>
                </Tool1>{disabled}
                """);
    }

    private static string SwissDesignAtNinety => Xml.Replace("</AxisBPos>",
        """<DesignTimeValue DefaultValue="90"/></AxisBPos>""");

    private async Task<JsonElement> AuditSwiss(string xml, double angle, JsonElement? expectedAxes = null)
    {
        var (path, digest) = WriteOsdOnlyAudit(xml);
        return JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(
            path, digest, ["AxisX1", "AxisB"], swissHeadDeg: angle, expectedAxes: expectedAxes));
    }

    private static void EqualBounds(JsonElement bounds, double[] min, double[] max)
    {
        Assert.Equal(2, bounds.GetArrayLength());
        EqualValues(min, bounds[0].Deserialize<double[]>()!);
        EqualValues(max, bounds[1].Deserialize<double[]>()!);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(8, 9)]
    public async Task PreviewsFirstEightSnapsInX1(int fixedCount, int rotatingCount)
    {
        if (!OperatingSystem.IsWindows()) return;
        // The first link to x.osd belongs to another node. The cached snapshot must still have its samples.
        var (path, digest) = WriteOsdOnlyAudit(Xml.Replace("<AxisY1>",
            """<ImageFile DefaultValue="x.osd"/><AxisY1>"""));
        AppendPointSnaps("x", fixedCount);
        AppendPointSnaps("b", rotatingCount);

        var report = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            ["AxisX1", "AxisB"], swissHeadDeg: 90));
        Assert.Equal(3, report.GetProperty("linkCount").GetInt32());
        Assert.Equal(root.GetFiles("*.osd").Sum(file => file.Length), report.GetProperty("uniqueBytes").GetInt64());
        var head = report.GetProperty("swissHead");
        CheckPreview(head.GetProperty("fixedSnaps"), fixedCount, -28.25, 55.75, [0,1,0], [0,-1,0]);
        CheckPreview(head.GetProperty("rotatingSnaps"), rotatingCount, -23.25, 53.75, [0,0,1], [0,0,-1]);

        static void CheckPreview(JsonElement snaps, int count, double y, double z, double[] normal, double[] readerNormal)
        {
            Assert.Equal(count, snaps.GetProperty("snapCount").GetInt32());
            Assert.Equal(count > 8, snaps.GetProperty("hasMoreSnaps").GetBoolean());
            var preview = snaps.GetProperty("snapPreview");
            Assert.Equal(Math.Min(count, 8), preview.GetArrayLength());
            int index = 0;
            foreach (var snap in preview.EnumerateArray())
            {
                Assert.Equal(index, snap.GetProperty("index").GetInt32());
                Assert.Equal("point", snap.GetProperty("kind").GetString());
                var geometry = snap.GetProperty("geometry");
                EqualValues([13.5 + index, y, z], geometry.GetProperty("position").Deserialize<double[]>()!);
                EqualValues(normal, geometry.GetProperty("normal").Deserialize<double[]>()!);
                EqualValues(readerNormal, snap.GetProperty("readerNormal").Deserialize<double[]>()!);
                index++;
            }
        }
    }

    [Theory]
    [InlineData(null, 8)]
    [InlineData(16, 16)]
    public async Task SwissSnapLimitAppliesToBothHalvesOfEveryPoseWithASharedOsd(int? limit, int previewCount)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml.Replace("b.osd", "x.osd").Replace("<AxisY1>",
            """<ImageFile DefaultValue="x.osd"/><AxisY1>"""));
        AppendPointSnaps("x", 17);

        var report = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            ["AxisX1", "AxisB"], swissHeadAnglesDeg: [0, 90], swissSnapLimit: limit));
        Assert.Equal(3, report.GetProperty("linkCount").GetInt32());
        var heads = report.GetProperty("swissHeads");
        Assert.Equal(new double[] { 0, 90 },
            heads.EnumerateArray().Select(head => head.GetProperty("angleDeg").GetDouble()));
        foreach (var head in heads.EnumerateArray())
        {
            CheckSnapLimit(head.GetProperty("fixedSnaps"), 17, previewCount);
            CheckSnapLimit(head.GetProperty("rotatingSnaps"), 17, previewCount);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(32)]
    public async Task SwissSnapLimitAcceptsInclusiveBoundariesForSinglePose(int limit)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml);
        AppendPointSnaps("x", 32);
        AppendPointSnaps("b", 33);

        var report = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            ["AxisX1", "AxisB"], swissHeadDeg: 90, swissSnapLimit: limit));
        var head = report.GetProperty("swissHead");
        CheckSnapLimit(head.GetProperty("fixedSnaps"), 32, limit);
        CheckSnapLimit(head.GetProperty("rotatingSnaps"), 33, limit);
    }

    private static void CheckSnapLimit(JsonElement snaps, int totalCount, int previewCount)
    {
        Assert.Equal(totalCount, snaps.GetProperty("snapCount").GetInt32());
        Assert.Equal(totalCount > previewCount, snaps.GetProperty("hasMoreSnaps").GetBoolean());
        Assert.Equal(Enumerable.Range(0, previewCount),
            snaps.GetProperty("snapPreview").EnumerateArray().Select(snap => snap.GetProperty("index").GetInt32()));
    }

    private void AppendPointSnaps(string image, int count)
    {
        using var writer = new BinaryWriter(File.Open(Path.Combine(root.FullName, image + ".osd"),
            FileMode.Append, FileAccess.Write));
        for (int index = 0; index < count; index++)
        {
            writer.Write((byte)8);
            foreach (double value in new[] { 1.0 + index, 2, 3, 0, 1, 0 })
                writer.Write(value);
        }
    }

    [Fact]
    public async Task PreviewsFloatRoundedOsdWithoutChangingTheStoredTransform()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml);
        double q = 0.99999988f, e = 1 - q;
        double[] local = [0,-e,-q,1, q,0,-e,2, e,-q,0,3, 0,0,0,1];
        Assert.False(AssemblyTools.IsRigid(local));
        WriteOsd("x", local);
        WriteOsd("b", local);
        using (var writer = new BinaryWriter(File.Open(Path.Combine(root.FullName, "b.osd"), FileMode.Append)))
        {
            writer.Write((byte)8);
            foreach (double value in new[] { 1.0, 0, 0, 1, 0, 0 }) writer.Write(value);
        }
        var result = await OsdTools.AuditMachineFiles(path, digest, ["AxisX1", "AxisB"], swissHeadDeg: 90);
        var head = JsonSerializer.Deserialize<JsonElement>(result).GetProperty("swissHead");
        Assert.Equal(local, head.GetProperty("fixedToX1").Deserialize<double[]>());
        var snap = head.GetProperty("rotatingSnaps").GetProperty("snapPreview")[0].GetProperty("geometry");
        EqualValues([15.5 + e, -24.25, 39.75 + q], snap.GetProperty("position").Deserialize<double[]>()!);
        EqualBounds(head.GetProperty("rotatingBoundsMm"),
            [15.5 - 10 * q, -34.25, 39.75 - 10 * e], [15.5 + 10 * e, -24.25, 39.75 + 10 * q]);
        EqualValues([e, 0, q], snap.GetProperty("normal").Deserialize<double[]>()!);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(1.00001, 0)]
    [InlineData(1, 0.00001)]
    [InlineData(1.00000001, 0)]
    public async Task RejectsReflectionsScaleShearAndNonFloatDrift(double diagonal, double shear)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml);
        WriteOsd("b", [diagonal,shear,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1]);
        await Reject("OSD_SOURCE_MATRIX",
            () => OsdTools.AuditMachineFiles(path, digest, ["AxisX1", "AxisB"], swissHeadDeg: 37));
    }

    [Fact]
    public async Task EmptyFixedAxisRetainsItsLinkWithoutInventingAnImagePose()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml);
        var image = Path.Combine(root.FullName, "x.osd");
        var data = File.ReadAllBytes(image);
        OsdExchange.Read(data, default, out int offset);
        File.WriteAllBytes(image, data[..(offset + 129)]);
        var report = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            ["AxisB"], swissHeadDeg: 0));
        var link = Assert.Single(report.GetProperty("links").EnumerateArray(),
            item => item.GetProperty("parentId").GetString() == "AxisX1");
        Assert.True(link.GetProperty("referencesValid").GetBoolean());
        Assert.Equal("metadata_only", link.GetProperty("osd").GetProperty("status").GetString());
        var head = report.GetProperty("swissHead");
        Assert.Equal(JsonValueKind.Null, head.GetProperty("fixedToX1").ValueKind);
        Assert.Equal(JsonValueKind.Null, head.GetProperty("fixedSnaps").ValueKind);
        Assert.Equal(JsonValueKind.Null, head.GetProperty("fixedBoundsMm").ValueKind);
        Assert.Equal(JsonValueKind.Null, head.GetProperty("surfaceSeparation").ValueKind);
        Assert.Equal(16, head.GetProperty("rotatingToX1").GetArrayLength());
    }

    [Fact]
    public async Task RejectsSwissHeadAuditOutsideManualProfileOrRange()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml);
        await Reject("SWISS_CONTACT_RANGE",
            () => OsdTools.AuditMachineFiles(path, digest, ["AxisX1", "AxisB"], swissHeadDeg: 91));

        var (wrongProfilePath, wrongProfileDigest) = WriteOsdOnlyAudit(Xml.Replace("Manual", "Auto"));
        await Reject("SWISS_CONTACT_LAYOUT",
            () => OsdTools.AuditMachineFiles(wrongProfilePath, wrongProfileDigest,
                ["AxisX1", "AxisB"], swissHeadDeg: 90));
        var (customPath, customDigest) = WriteOsdOnlyAudit(Xml.Replace("<AxisB>", "<AxisB><Matrix/>"));
        await Reject("SWISS_CONTACT_LAYOUT",
            () => OsdTools.AuditMachineFiles(customPath, customDigest, ["AxisX1", "AxisB"], swissHeadDeg: 0));
    }

    [Theory]
    [InlineData("<SCType ID='DesignTimeValue' DefaultValue='12.5'/>")]
    [InlineData("<DesignTimeValue ID='Other' DefaultValue='12.5'/>")]
    [InlineData("<DesignTimeValue DefaultValue='12.5'/><SCType ID='DesignTimeValue' DefaultValue='45'/>")]
    [InlineData("<d:DesignTimeValue xmlns:d='urn:unknown' DefaultValue='12.5'/>")]
    public async Task RejectsAmbiguousDesignAngleBeforePlacingHead(string declaration)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml.Replace("</AxisBPos>", declaration + "</AxisBPos>"));
        await Reject("SWISS_CONTACT_LAYOUT",
            () => OsdTools.AuditMachineFiles(path, digest, ["AxisX1", "AxisB"], swissHeadDeg: 37.5));
    }

    [Theory]
    [InlineData("<Scale DefaultValue='-1'/>")]
    [InlineData("<SCType ID='Scale' DefaultValue='2'/>")]
    [InlineData("<Scale/>")]
    [InlineData("<Scale DefaultValue='[Gain]'/>")]
    [InlineData("<Scale DefaultValue='1'/><SCType ID='Scale' DefaultValue='1'/>")]
    [InlineData("<AxisType DefaultValue='Linear'/>")]
    [InlineData("<SCType ID='ParameterName' DefaultValue='AxisC2Pos'/>")]
    [InlineData("<Point><X DefaultValue='1'/></Point>")]
    [InlineData("<SCType ID='DesignTimeAxisValue' DefaultValue='45'/>")]
    [InlineData("<SCType ID='Direction'/>")]
    public async Task RejectsUnsupportedBTransformsOnlyWhenComputingPoses(string setting)
    {
        if (!OperatingSystem.IsWindows()) return;
        var xml = Xml.Replace("<AxisB>", $"<AxisB>{setting}");
        var (path, digest) = WriteOsdOnlyAudit(xml);
        string[] required = ["AxisX1", "AxisB"];
        var audit = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest, required));
        Assert.Equal(2, audit.GetProperty("links").GetArrayLength());
        await Reject("SWISS_CONTACT_LAYOUT",
            () => OsdTools.AuditMachineFiles(path, digest, required, swissHeadDeg: 90));
        var x = Write("x", X);
        var b = Write("b", B);
        await Reject("SWISS_CONTACT_LAYOUT", () => Check(x, b, xml: xml));
    }

    [Theory]
    [InlineData("<AxisX1>", "<AxisX1 ID='AxisB'>")]
    [InlineData("<AxisB>", "<AxisB ID='AxisX1'>")]
    [InlineData("<AxisB>", "<AxisB><Scale DefaultValue='-1'/>")]
    [InlineData("<AxisB>", "<AxisB><Scale ID='Direction' DefaultValue='1'/>")]
    [InlineData("<AxisB>", "<AxisB><AxisType DefaultValue='Rotary'/><AxisType DefaultValue='Rotary'/>")]
    [InlineData("<AxisB>", "<AxisB><SCType ID='ParameterName' DefaultValue='AxisBPos'/><SCType ID='ParameterName' DefaultValue='AxisBPos'/>")]
    public async Task RejectsConflictingSwissAxisDeclarationsInPoseAudit(string original, string replacement)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, digest) = WriteOsdOnlyAudit(Xml.Replace(original, replacement));
        await Reject("SWISS_CONTACT_LAYOUT",
            () => OsdTools.AuditMachineFiles(path, digest, ["AxisX1", "AxisB"], swissHeadDeg: 90));
    }

    [Fact]
    public async Task AcceptsExplicitSwissAxisDefaultsInPoseAudit()
    {
        if (!OperatingSystem.IsWindows()) return;
        var xml = Xml.Replace("<AxisX1>", "<AxisX1 ID='AxisX1'>")
            .Replace("<AxisB>", "<AxisB ID='AxisB'><SCType ID='Scale' DefaultValue='1.0'/>" +
                "<AxisType DefaultValue='Rotary'/><ParameterName DefaultValue='AxisBPos'/>");
        var (path, digest) = WriteOsdOnlyAudit(xml);
        var audit = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            ["AxisX1", "AxisB"], swissHeadDeg: 90));
        Assert.Equal(JsonValueKind.Object, audit.GetProperty("swissHead").ValueKind);
    }

    [Fact]
    public async Task AcceptsExplicitSwissAxisDefaults()
    {
        if (!OperatingSystem.IsWindows()) return;
        var xml = Xml.Replace("<AxisB>", "<AxisB><SCType ID='Scale' DefaultValue='1.0'/>" +
            "<AxisType DefaultValue='Rotary'/><ParameterName DefaultValue='AxisBPos'/>");
        var result = await Check(Write("x", X), Write("b", B), xml: xml);
        Assert.True(JsonSerializer.Deserialize<JsonElement>(result).GetProperty("matches").GetBoolean());
    }

    [Fact]
    public async Task ReproducesGoodwaySw20WithLocalChMakerCopy()
    {
        var path = Environment.GetEnvironmentVariable("MM_TEST_GOODWAY_XML");
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(path)) return;
        var digest = OsdTools.Hash(await File.ReadAllBytesAsync(path));
        var audit = JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest,
            ["Schema", "AxisX1", "AxisY1", "AxisZ1", "AxisX2", "AxisZ2", "AxisC2"]));
        Assert.True(audit.GetProperty("complete").GetBoolean());
        var links = audit.GetProperty("links").EnumerateArray().ToArray();
        Assert.Equal(24, links.Length);
        ChPairBody Body(string id, double x, double y, double z1, double z2)
        {
            var link = Assert.Single(links, item => item.GetProperty("parentId").GetString() == id);
            Assert.Equal(0, link.GetProperty("ch").GetProperty("hullData").GetProperty("mode").GetInt32());
            double[] Pose(double z) => [1,0,0,x, 0,1,0,y, 0,0,1,z, 0,0,0,1];
            return new(id, link.GetProperty("osd").GetProperty("sha256").GetString()!,
                link.GetProperty("ch").GetProperty("sha256").GetString()!, Pose(z1), Pose(z2));
        }

        var first = Body("AxisX1", 20, -137, 0, 0);
        var second = Body("AxisC2", 0, 0, -182, -47);
        var result = JsonSerializer.Deserialize<JsonElement>(await OsdTools.CheckChPair(path, digest, first, second));
        Assert.True(result.GetProperty("matches").GetBoolean());
        var separation = result.GetProperty("separation");
        var overlap = result.GetProperty("overlap");
        Assert.InRange(separation.GetProperty("projectionMm").GetDouble(), 74.4, 74.6);
        Assert.True(overlap.GetProperty("projectionMm").GetDouble() < -0.001);
        Assert.True(overlap.GetProperty("pairsTested").GetInt32() > 0);
        var pairs = result.GetProperty("firstHullCount").GetInt32() * result.GetProperty("secondHullCount").GetInt32();
        foreach (var pose in new[] { separation, overlap })
            Assert.Equal(pairs, pose.GetProperty("pairsTested").GetInt32() +
                pose.GetProperty("pairsSeparatedByBounds").GetInt32());
    }

    [Fact]
    public async Task RechecksBothToolsAfterStaleChOverStdio()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var fixedBody = Write("x", X);
        var rotating = Write("b", B);
        var path = Path.Combine(root.FullName, "test.xml");
        await File.WriteAllTextAsync(path, Xml, token);
        var digest = OsdTools.Hash(await File.ReadAllBytesAsync(path, token));
        var server = Environment.GetEnvironmentVariable("MM_TEST_SERVER") ?? typeof(OsdTools).Assembly.Location;
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Name = "Contact tests", Command = "dotnet", Arguments = [server], WorkingDirectory = root.FullName
        }), cancellationToken: token);
        var tools = await client.ListToolsAsync(cancellationToken: token);
        foreach (var name in new[] { "check_swiss_ch_pair", "check_ch_pair" })
            Assert.True(Assert.Single(tools, item => item.Name == name).ProtocolTool.Annotations?.ReadOnlyHint);

        async Task<JsonElement> Call(string tool, Dictionary<string, object?> args, string? error = null)
        {
            args["path"] = path;
            args["sourceSha256"] = digest;
            var response = await client.CallToolAsync(tool, args, cancellationToken: token);
            var text = Assert.Single(response.Content.OfType<TextContentBlock>()).Text!;
            Assert.True((response.IsError == true) == (error != null), text);
            if (error == null) return JsonSerializer.Deserialize<JsonElement>(text);
            Assert.Contains(error, text);
            return default;
        }

        var swiss = new Dictionary<string, object?>
        {
            ["fixedBody"] = fixedBody, ["rotatingBody"] = rotating, ["separatedDeg"] = 0, ["overlapDeg"] = 90
        };
        var ch = Path.Combine(root.FullName, "b.ch");
        var bytes = await File.ReadAllBytesAsync(ch, token);
        await File.WriteAllBytesAsync(ch, [.. bytes, 0], token);
        await Call("check_swiss_ch_pair", swiss, "SWISS_CONTACT_DIGEST_MISMATCH");
        await File.WriteAllBytesAsync(ch, bytes, token);
        var result = await Call("check_swiss_ch_pair", swiss);
        Assert.True(result.GetProperty("matches").GetBoolean());
        ChPairBody Body(string id, SwissBodyHashes hashes, string transform) => new(id, hashes.OsdSha256,
            hashes.ChSha256, result.GetProperty("separation").GetProperty(transform).Deserialize<double[]>()!,
            result.GetProperty("overlap").GetProperty(transform).Deserialize<double[]>()!);
        var generic = await Call("check_ch_pair", new()
        {
            ["firstBody"] = Body("AxisX1", fixedBody, "firstToFrame"),
            ["secondBody"] = Body("AxisB", rotating, "secondToFrame")
        });
        Assert.True(generic.GetProperty("matches").GetBoolean());
        foreach (string pose in new[] { "separation", "overlap" })
            Assert.Equal(result.GetProperty(pose).GetProperty("projectionMm").GetDouble(),
                generic.GetProperty(pose).GetProperty("projectionMm").GetDouble(), 8);
    }

    [Fact]
    public async Task ComparesPinnedPairAtTwoAnglesWithoutApplyingImageMatrixTwice()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixedBody = Write("x", X);
        var rotating = Write("b", B);
        var result = JsonSerializer.Deserialize<JsonElement>(await Check(fixedBody, rotating));
        Assert.True(result.GetProperty("matches").GetBoolean());
        Assert.False(result.GetProperty("motionChecked").GetBoolean());
        Assert.False(result.GetProperty("camVerified").GetBoolean());
        Assert.False(result.GetProperty("shapeMatchChecked").GetBoolean());
        Assert.Equal(10, result.GetProperty("separation").GetProperty("projectionMm").GetDouble(), 8);
        Assert.Equal(-9, result.GetProperty("overlap").GetProperty("projectionMm").GetDouble(), 8);
        var withSpindles = Xml.Replace("<AxisY1>", """
            <AxisZ1><AxisC1><ImageFile DefaultValue="c1.osd"/></AxisC1></AxisZ1>
            <AxisX2><AxisZ2><AxisC2><ImageFile DefaultValue="c2.osd"/></AxisC2></AxisZ2></AxisX2>
            <AxisY1>
            """);
        Assert.True(JsonSerializer.Deserialize<JsonElement>(await Check(fixedBody, rotating, xml: withSpindles))
            .GetProperty("matches").GetBoolean());
        var reversed = JsonSerializer.Deserialize<JsonElement>(await Check(fixedBody, rotating, 90, 0));
        Assert.False(reversed.GetProperty("matches").GetBoolean());
        var changed = JsonSerializer.Deserialize<JsonElement>(await Check(fixedBody, rotating, xml:
            Xml.Replace("</AxisBPos>", """<DesignTimeValue DefaultValue="90"/></AxisBPos>""")));
        Assert.Equal(0, changed.GetProperty("overlap").GetProperty("effectiveDeg").GetDouble());
        Assert.False(changed.GetProperty("matches").GetBoolean());
    }

    [Fact]
    public async Task UsesTwoExplicitBasePosesForNodesOutsideTheManualBProfile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var a = Write("x", X);
        var b = Write("b", B);
        var path = Path.Combine(root.FullName, "machine.xml");
        const string xml = """
            <Schema><AxisX1><ImageFile DefaultValue="x.osd" CHFileName="x.ch"/></AxisX1>
              <SCType ID="AxisC2"><ImageFile DefaultValue="b.osd" CHFileName="b.ch"/></SCType></Schema>
            """;
        File.WriteAllText(path, xml);
        string digest = OsdTools.Hash(File.ReadAllBytes(path));
        double[] identity = [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1];
        var first = new ChPairBody("AxisX1", a.OsdSha256, a.ChSha256, identity, identity);
        var second = new ChPairBody("AxisC2", b.OsdSha256, b.ChSha256,
            [0,0,1,12.5, 0,1,0,-25.25, -1,0,0,37.75, 0,0,0,1],
            [0,0,1,12.5, 1,0,0,-25.25, 0,1,0,37.75, 0,0,0,1]);
        var report = JsonSerializer.Deserialize<JsonElement>(await OsdTools.CheckChPair(path, digest, first, second));
        Assert.Equal("mm.ch-pair/1", report.GetProperty("schema").GetString());
        Assert.True(report.GetProperty("matches").GetBoolean());
        Assert.False(report.GetProperty("posesChecked").GetBoolean());
        Assert.Equal(10, report.GetProperty("separation").GetProperty("projectionMm").GetDouble(), 8);
        Assert.Equal(-9, report.GetProperty("overlap").GetProperty("projectionMm").GetDouble(), 8);
        await Reject("CH_PAIR_INPUT", () => OsdTools.CheckChPair(path, digest, first, first));
        await Reject("CH_PAIR_INPUT", () => OsdTools.CheckChPair(path, digest, first, second with { OverlapToBase = [] }));
        await Reject("CH_PAIR_MISSING_LINK", () => OsdTools.CheckChPair(path, digest, first, second with { NodeId = "C2" }));
        File.WriteAllText(path, xml.Replace("</Schema>", "<AxisX1><ImageFile/></AxisX1></Schema>"));
        await Reject("OSD_DIGEST_MISMATCH", () => OsdTools.CheckChPair(path, digest, first, second));
        await Reject("CH_PAIR_AMBIGUOUS_LINK", () => OsdTools.CheckChPair(path,
            OsdTools.Hash(File.ReadAllBytes(path)), first, second));
    }

    [Fact]
    public async Task SharedFilesUseSeparatePlacementsAndIndependentPins()
    {
        if (!OperatingSystem.IsWindows()) return;
        var pin = Write("x", X);
        string path = Path.Combine(root.FullName, "shared.xml");
        File.WriteAllText(path, """
            <Schema><A><ImageFile DefaultValue="x.osd" CHFileName="x.ch"/></A>
            <B><ImageFile DefaultValue="X.OSD" CHFileName="X.CH"/></B></Schema>
            """);
        string digest = OsdTools.Hash(File.ReadAllBytes(path));
        double[] pose = [1,0,0,1e15, 0,1,0,0, 0,0,1,0, 0,0,0,1];
        var first = new ChPairBody("A", pin.OsdSha256, pin.ChSha256, pose, pose);
        var second = first with { NodeId = "B", SeparatedToBase = [.. pose] };
        second.SeparatedToBase[3] += 12;
        var report = JsonSerializer.Deserialize<JsonElement>(await OsdTools.CheckChPair(path, digest, first, second));
        Assert.True(report.GetProperty("matches").GetBoolean());
        Assert.Equal(2, report.GetProperty("separation").GetProperty("projectionMm").GetDouble(), 8);
        await Reject("SWISS_CONTACT_DIGEST_MISMATCH", () => OsdTools.CheckChPair(path, digest,
            first, second with { ChSha256 = new string('0', 64) }));
    }

    [Fact]
    public void RequiresOneMatchingMatrixPerHullAndRejectsOversizedCollections()
    {
        if (!OperatingSystem.IsWindows()) return;
        Write("x", X);
        var ch = File.ReadAllBytes(Path.Combine(root.FullName, "x.ch"));
        var header = ch[..105];
        var matrix = ch[105..234];
        var geometry = ch[234..];
        void Invalid(string code, byte[] input) => Assert.Equal(code, Assert.Throws<McpException>(
            () => ChGeometry.Decode(input, X, default)).Message);
        Invalid("CH_MATRIX_ORDER", [.. header, .. geometry]);
        Invalid("CH_MATRIX_ORDER", [.. header, .. matrix, .. matrix, .. geometry]);
        Invalid("CH_MATRIX_ORDER", [.. ch, .. matrix]);
        Invalid("CH_MATRIX_ORDER", [.. ch, .. geometry]);
        Invalid("CH_INVALID", ch[..^1]);
        Assert.Equal(2, ChGeometry.Decode([.. ch, .. matrix, .. geometry], X, default).Length);
        Invalid("CH_CONTACT_LIMIT", [.. header, .. Enumerable.Repeat(ch[105..], 257).SelectMany(h => h)]);
    }

    [Fact]
    public async Task TouchingAtTheSecondPoseIsNotAnOverlap()
    {
        if (!OperatingSystem.IsWindows()) return;
        var x = Write("x", X);
        double[] pose = [.. B];
        pose[7] = 5; // Rotated Z ends at 15 relative to the pivot, where the fixed cube begins.
        var rotating = Write("b", pose);
        var result = JsonSerializer.Deserialize<JsonElement>(await Check(x, rotating));
        Assert.Equal("separated", result.GetProperty("separation").GetProperty("status").GetString());
        Assert.Equal("within_tolerance", result.GetProperty("overlap").GetProperty("status").GetString());
        Assert.False(result.GetProperty("matches").GetBoolean());
    }

    [Fact]
    public async Task ChecksEachDigestEvenWhenFileNamesStayTheSame()
    {
        if (!OperatingSystem.IsWindows()) return;
        var x = Write("x", X);
        var b = Write("b", B);
        string stale = new('0', 64);
        await Reject("SWISS_CONTACT_DIGEST_MISMATCH", () => Check(x with { OsdSha256 = stale }, b));
        await Reject("SWISS_CONTACT_DIGEST_MISMATCH", () => Check(x with { ChSha256 = stale }, b));
        await Reject("SWISS_CONTACT_DIGEST_MISMATCH", () => Check(x, b with { OsdSha256 = stale }));
        await Reject("SWISS_CONTACT_DIGEST_MISMATCH", () => Check(x, b with { ChSha256 = stale }));
        await Reject("SWISS_CONTACT_DIGEST_FORMAT", () => Check(x, b with { ChSha256 = "stale" }));
        File.Copy(Path.Combine(root.FullName, "x.ch"), Path.Combine(root.FullName, "b.ch"), true);
        await Reject("CH_MATRIX_MISMATCH", () => Check(x, b with { ChSha256 = x.ChSha256 }));
    }

    [Theory]
    [InlineData("Manual", "Auto", "SWISS_CONTACT_LAYOUT")]
    [InlineData("SwissType2FBMachine", "Other", "SWISS_CONTACT_LAYOUT")]
    [InlineData("<AxisB>", "<AxisB><ImageFile/>", "SWISS_CONTACT_LAYOUT")]
    [InlineData("b.ch", "x.ch", "SWISS_CONTACT_PATH")]
    [InlineData("b.ch", "../x.ch", "SWISS_CONTACT_PATH")]
    public async Task RejectsWrongProfileOrLinks(string before, string after, string code)
    {
        if (!OperatingSystem.IsWindows()) return;
        var x = Write("x", X);
        var b = Write("b", B);
        await Reject(code, () => Check(x, b, xml: Xml.Replace(before, after)));
    }

    [Theory]
    [InlineData(0, 0, 0.001)]
    [InlineData(0, 91, 0.001)]
    [InlineData(double.NaN, 90, 0.001)]
    [InlineData(0, 90, 0)]
    public Task RejectsBadPositionsBeforeOpeningFiles(double start, double end, double tolerance) =>
        Reject("SWISS_CONTACT_RANGE", () => OsdTools.CheckSwissChPair("", "", null!, null!, start, end, tolerance));

    private static async Task Reject(string code, Func<Task<string>> call) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<McpException>(call)).Message);

    private static void EqualValues(double[] expected, double[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], actual[i], 8);
    }

    private Task<string> Check(SwissBodyHashes x, SwissBodyHashes b, double first = 0, double second = 90,
        string xml = Xml)
    {
        var path = Path.Combine(root.FullName, "test.xml");
        File.WriteAllText(path, xml);
        return OsdTools.CheckSwissChPair(path, OsdTools.Hash(File.ReadAllBytes(path)), x, b, first, second);
    }

    private (string Path, string Digest) WriteOsdOnlyAudit(string xml)
    {
        WriteOsd("x", X);
        WriteOsd("b", B);
        var path = Path.Combine(root.FullName, "audit.xml");
        File.WriteAllText(path, xml.Replace("x.ch", "").Replace("b.ch", ""));
        return (path, OsdTools.Hash(File.ReadAllBytes(path)));
    }

    private byte[] WriteOsd(string name, double[] matrix, OsdMesh? mesh = null)
    {
        byte[] image = OsdMeshWriter.Encode(mesh ?? Cube, matrix, "SprutCAM", [1,1,1], default);
        File.WriteAllBytes(Path.Combine(root.FullName, name + ".osd"), image);
        return image;
    }

    private SwissBodyHashes Write(string name, double[] matrix)
    {
        byte[] image = WriteOsd(name, matrix);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("SprutCAM: CH stream file (version 1.00)");
        buffer.Position = 101;
        writer.Write(1);
        writer.Write((byte)1);
        for (int col = 0; col < 4; col++)
        for (int row = 0; row < 4; row++) writer.Write(matrix[4 * row + col]);
        writer.Write((byte)0);
        foreach (var point in Cube.Vertices)
        {
            writer.Write((byte)3);
            for (int i = 0; i < 12; i += 4)
                writer.Write(matrix[i] * point[0] + matrix[i+1] * point[1] + matrix[i+2] * point[2] + matrix[i+3]);
        }
        foreach (var face in Cube.Triangles)
        {
            writer.Write((byte)5);
            foreach (int i in face) writer.Write(i);
        }
        writer.Write((byte)2);
        byte[] ch = buffer.ToArray();
        File.WriteAllBytes(Path.Combine(root.FullName, name + ".ch"), ch);
        return new(OsdTools.Hash(image), OsdTools.Hash(ch));
    }

    public void Dispose() => root.Delete(true);
}
