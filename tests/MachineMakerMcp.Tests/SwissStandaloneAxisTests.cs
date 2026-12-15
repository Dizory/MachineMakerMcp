using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissStandaloneAxisTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-swiss-axes-");
    private const string Machine = """
        <SCType Type="SwissLathe2ChannelTemplate" Enabled="True">
          <MachineDimensions><BAxis><Enabled DefaultValue="False"/></BAxis>
            <Y2Axis DefaultValue="False"/></MachineDimensions>
          <MachineStateParameters>
            <AxisX1Pos><Min DefaultValue="-202"/><Max DefaultValue="0"/></AxisX1Pos>
            <AxisY2Pos/>
            <AxisZ2Pos><Min DefaultValue="-180"/><Max DefaultValue="1"/>
              <InitialValue DefaultValue="-180"/></AxisZ2Pos>
          </MachineStateParameters>
          <Schema><AxisX1><ImageFile DefaultValue="missing.osd"/></AxisX1></Schema>
        </SCType>
        """;
    private const string X1 = """
        {"role":"X1","parentRole":"Y1","axis":"X1","connection":"Linear","directionInBaseAtHome":[1,0,0],
         "units":"mm","min":-202,"max":0,"limitsEnabled":false,"control":"Continues"}
        """;

    private async Task<JsonElement> Audit(string machine = Machine, string? expectation = null, bool standalone = true)
    {
        string path = Path.Combine(folder.FullName, "machine.xml");
        File.WriteAllText(path, $"<SCCollection>{machine}</SCCollection>");
        var digest = OsdTools.Hash(File.ReadAllBytes(path));
        JsonElement? rows = expectation == null ? null : JsonSerializer.Deserialize<JsonElement>($"[{expectation}]");
        return JsonSerializer.Deserialize<JsonElement>(await OsdTools.AuditMachineFiles(path, digest, ["AxisX1"],
            expectedAxes: rows, swissAxesOnly: standalone));
    }

    [Fact]
    public async Task DisabledBNeedsNeitherHeadImageNorAnAngleToReadExplicitTravel()
    {
        if (!OperatingSystem.IsWindows()) return;
        var plain = await Audit(standalone: false);
        var report = await Audit(expectation: X1);
        Assert.False(plain.TryGetProperty("xmlAxisParameters", out _));
        foreach (var field in plain.EnumerateObject())
            Assert.True(JsonElement.DeepEquals(field.Value, report.GetProperty(field.Name)), field.Name);
        Assert.False(report.GetProperty("complete").GetBoolean());
        Assert.False(report.TryGetProperty("swissHead", out _));
        Assert.False(report.TryGetProperty("swissHeads", out _));
        var axes = report.GetProperty("xmlAxisParameters").EnumerateArray()
            .ToDictionary(a => a.GetProperty("axis").GetString()!);
        Assert.Equal(9, axes.Count);
        Assert.True(axes["B"].GetProperty("explicitlyDisabled").GetBoolean());
        Assert.True(axes["Y2"].GetProperty("explicitlyDisabled").GetBoolean());
        Assert.Equal("limits_only", axes["X1"].GetProperty("status").GetString());
        Assert.Equal(-202, axes["X1"].GetProperty("min").GetDouble());
        Assert.Equal(JsonValueKind.Null, axes["X1"].GetProperty("initialValue").ValueKind);
        Assert.Equal(-180, axes["Z2"].GetProperty("initialValue").GetDouble());
        var comparison = report.GetProperty("xmlAxisComparison");
        Assert.True(comparison.GetProperty("matches").GetBoolean());
        Assert.Equal(2, comparison.GetProperty("comparedFields").GetInt32());
    }

    [Theory]
    [InlineData("\"limitsEnabled\":true")]
    [InlineData("\"limitsEnabled\":false,\"home\":0")]
    public async Task MissingInitialValueCannotSatisfyHomeOrRangeChecks(string options)
    {
        if (!OperatingSystem.IsWindows()) return;
        var row = X1.Replace("\"limitsEnabled\":false", options).Replace("-202", "-201");
        var audit = await Audit(expectation: row);
        var comparison = audit.GetProperty("xmlAxisComparison");
        Assert.False(comparison.GetProperty("matches").GetBoolean());
        Assert.Equal(0, comparison.GetProperty("comparedCount").GetInt32());
        Assert.Equal(2, comparison.GetProperty("comparedFields").GetInt32());
        var unresolved = Assert.Single(comparison.GetProperty("unresolved").EnumerateArray());
        Assert.Equal("limits_only", unresolved.GetProperty("status").GetString());
        var difference = Assert.Single(comparison.GetProperty("differences").EnumerateArray());
        Assert.Equal("min", difference.GetProperty("field").GetString());
        Assert.Equal(-202, difference.GetProperty("actual").GetDouble());
    }

    [Theory]
    [InlineData("<Max DefaultValue='NaN'/>", "invalid")]
    [InlineData("<Max DefaultValue='0'/><Max DefaultValue='1'/>", "ambiguous")]
    [InlineData("<Max DefaultValue='0'/><InitialValue/>", "invalid")]
    [InlineData("", "incomplete")]
    public async Task DoesNotRecoverAmbiguousOrInvalidLimits(string replacement, string status)
    {
        if (!OperatingSystem.IsWindows()) return;
        var report = await Audit(Machine.Replace("<Max DefaultValue=\"0\"/>", replacement));
        var row = report.GetProperty("xmlAxisParameters")[0];
        Assert.Equal(status, row.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("min").ValueKind);
        Assert.False(report.TryGetProperty("xmlAxisComparison", out _));
    }

    [Fact]
    public async Task RequiresOneEnabledSwissMachine()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (string xml in new[] { Machine + Machine, Machine.Replace("Enabled=\"True\"", "Enabled=\"False\"") })
            Assert.Equal("SWISS_AXES_LAYOUT", (await Assert.ThrowsAsync<McpException>(() => Audit(xml))).Message);
    }

    [Fact]
    public async Task RejectsHeadOptionsBeforeOpeningFiles()
    {
        foreach (var call in new Func<Task<string>>[]
        {
            () => OsdTools.AuditMachineFiles("", "", ["X"], swissAxesOnly: true, swissHeadDeg: 0),
            () => OsdTools.AuditMachineFiles("", "", ["X"], swissAxesOnly: true, swissHeadAnglesDeg: [90]),
            () => OsdTools.AuditMachineFiles("", "", ["X"], swissAxesOnly: true, swissSnapLimit: 1),
            () => OsdTools.AuditMachineFiles("", "", ["X"], swissAxesOnly: true, swissHolderSnaps: JsonSerializer.SerializeToElement(new { }))
        })
            Assert.Equal("SWISS_AXES_MODE_CONFLICT", (await Assert.ThrowsAsync<McpException>(call)).Message);
    }

    public void Dispose() => folder.Delete(true);
}

public sealed class SwissStandaloneAxisParameterTests
{
    private const string DisabledB = "<BAxis><Enabled DefaultValue='False'/></BAxis>";
    private const string DisabledY2 = "<Y2Axis DefaultValue='False'/>";

    [Theory]
    [InlineData("", "missing")]
    [InlineData("<MachineStateParameters/><MachineStateParameters/>", "ambiguous")]
    [InlineData("<MachineStateParameters><AxisBPos/><AxisBPos/><AxisY2Pos/><AxisY2Pos/></MachineStateParameters>", "ambiguous")]
    public void StandalonePreservesExplicitDisableWhenNumbersAreUnavailable(string state, string status)
    {
        var machine = XElement.Parse($"<SCType><MachineDimensions>{DisabledB}{DisabledY2}</MachineDimensions>{state}</SCType>");
        var standalone = OsdTools.ReadSwissAxisParameters(machine, standalone: true);
        var ordinary = OsdTools.ReadSwissAxisParameters(machine);

        foreach (string axis in new[] { "B", "Y2" })
        {
            var expected = new OsdTools.XmlAxisParameter(axis, status);
            Assert.Equal(expected with { ExplicitlyDisabled = true }, Assert.Single(standalone, row => row.Axis == axis));
            Assert.Equal(expected, Assert.Single(ordinary, row => row.Axis == axis));
        }
    }

    [Theory]
    [InlineData("<MachineDimensions>" + DisabledB + DisabledB + DisabledY2 + "</MachineDimensions>", false, true)]
    [InlineData("<MachineDimensions><BAxis><Enabled DefaultValue='False'/><Enabled DefaultValue='False'/></BAxis>"
        + DisabledY2 + "</MachineDimensions>", false, true)]
    [InlineData("<MachineDimensions>" + DisabledB + DisabledY2 + DisabledY2 + "</MachineDimensions>", true, false)]
    [InlineData("<MachineDimensions>" + DisabledB + DisabledY2 + "</MachineDimensions><MachineDimensions/>", false, false)]
    public void StandaloneRequiresAnUnambiguousDisableSwitch(string dimensions, bool bDisabled, bool y2Disabled)
    {
        var machine = XElement.Parse($"<SCType>{dimensions}</SCType>");
        var rows = OsdTools.ReadSwissAxisParameters(machine, standalone: true);

        Assert.Equal(new OsdTools.XmlAxisParameter("B", "missing") { ExplicitlyDisabled = bDisabled },
            Assert.Single(rows, row => row.Axis == "B"));
        Assert.Equal(new OsdTools.XmlAxisParameter("Y2", "missing") { ExplicitlyDisabled = y2Disabled },
            Assert.Single(rows, row => row.Axis == "Y2"));
    }
}
