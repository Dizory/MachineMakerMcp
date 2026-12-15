using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicTcpCalibrationTests
{
    [Theory]
    [InlineData("AbbRobotTemplate", "q2", 0, 0.7071067811865476, 10, 20, 30)]
    [InlineData("KukaRobotTemplate", "C", 2, -90, -20, -10, -30)]
    [InlineData("FanucRobotTemplate", "W", 0, -90, 20, 10, -30)]
    [InlineData("UniversalRobotTemplate", "RX", 0, -90, 10, 20, 30)]
    public void ImportsThePanelCalibrationFieldsAndResetsLength(string template, string toolDataField, int component,
        double expectedComponent, double x, double y, double z)
    {
        using var tcp = JsonDocument.Parse("""
            {"toolLength":123.5,"calibration":{
              "id":"result","connectionId":"robot","createdAtTimestamp":1,"updatedAtTimestamp":2,
              "calibrationType":0,"dx":10,"dy":20,"dz":30,
              "r11":1,"r12":0,"r13":0,"r21":0,"r22":0,"r23":-1,"r31":0,"r32":1,"r33":0}}
            """);
        using var calculated = JsonDocument.Parse(OsdTools.CalculateRobotTcp(template, tcp.RootElement, "Tcp"));
        var result = calculated.RootElement;
        Assert.True(result.GetProperty("calibrationImported").GetBoolean());
        Assert.Equal(0, result.GetProperty("toolLengthMm").GetDouble());
        var conversion = result.GetProperty("calibrationConversion");
        Assert.False(conversion.GetProperty("physicalVerified").GetBoolean());
        var panel = conversion.GetProperty("panelRotation");
        Assert.Equal(expectedComponent, panel.GetProperty("components")[component].GetDouble(), 12);

        var edits = result.GetProperty("templateEdits").EnumerateArray().ToDictionary(
            item => item.GetProperty("path").GetString()!, item => item.GetProperty("value").GetDouble());
        Assert.Equal(0, edits["MachineDimensions/ToolData/ToolLength"]);
        Assert.Equal(expectedComponent, edits["MachineDimensions/ToolData/" + toolDataField], 12);
        var matrix = result.GetProperty("tcpInOwner").EnumerateArray().Select(value => value.GetDouble()).ToArray();
        Assert.Equal(x, matrix[3], 12);
        Assert.Equal(y, matrix[7], 12);
        Assert.Equal(z, matrix[11], 12);
        Assert.True(AssemblyTools.IsRigid(matrix));

        switch (template)
        {
            case "AbbRobotTemplate":
                Assert.Equal(1, matrix[9], 12);
                break;
            case "FanucRobotTemplate":
                Assert.Equal(-1, matrix[2], 12);
                break;
            case "KukaRobotTemplate":
                Assert.Equal(1, matrix[2], 12);
                break;
            case "UniversalRobotTemplate":
                var extracted = conversion.GetProperty("extractedRotation");
                Assert.Equal("deg", extracted.GetProperty("units").GetString());
                Assert.Equal(-90, extracted.GetProperty("components")[0].GetDouble(), 12);
                Assert.Equal("rad", panel.GetProperty("units").GetString());
                Assert.Equal(Math.Sin(-90), matrix[9], 12);
                break;
        }
    }

    [Theory]
    [InlineData("KukaRobotTemplate", 30, 90, 0)]
    [InlineData("FanucRobotTemplate", 0, 90, 30)]
    public void ImportsTheNativeSingularityBranch(string template, double first, double middle, double last)
    {
        using var tcp = JsonDocument.Parse("""
            {"calibration":{"calibrationType":"TCP","X":0,"Y":0,"Z":0,
              "R11":0,"R12":0,"R13":-1,"R21":-0.5,"R22":0.8660254037844386,"R23":0,
              "R31":0.8660254037844386,"R32":0.5,"R33":0}}
            """);
        using var result = JsonDocument.Parse(OsdTools.CalculateRobotTcp(template, tcp.RootElement));
        var fields = result.RootElement.GetProperty("calibrationConversion").GetProperty("panelRotation").GetProperty("components");
        Assert.Equal(first, fields[0].GetDouble(), 12);
        Assert.Equal(middle, fields[1].GetDouble(), 12);
        Assert.Equal(last, fields[2].GetDouble(), 12);
    }

    [Theory]
    [InlineData("""{"calibration":{"calibrationType":"FRAME"}}""", "FRAME calibration")]
    [InlineData("""{"calibration":{"calibrationType":1}}""", "FRAME calibration")]
    [InlineData("""{"calibration":{"calibrationType":0,"dx":1,"dy":2,"dz":3,"r11":1,"r12":0,"r13":0,"r21":0,"r22":1,"r23":0,"r31":0,"r32":0,"r33":-1}}""",
        "proper rotation matrix")]
    [InlineData("""{"position":[0,0,0],"calibration":{"calibrationType":"TCP"}}""", "replaces manual position and rotation")]
    public void RejectsMismatchedCalibrationData(string json, string reason)
    {
        using var tcp = JsonDocument.Parse(json);
        var error = Assert.Throws<McpException>(() => OsdTools.CalculateRobotTcp("AbbRobotTemplate", tcp.RootElement));
        Assert.Contains(reason, error.Message);
    }
}
