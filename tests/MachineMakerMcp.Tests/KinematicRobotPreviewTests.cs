using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicRobotPreviewTests
{
    [Fact]
    public async Task UnboundCartesianRailsMoveTheRobotBeforeItsRotaryJoint()
    {
        using var preview = JsonDocument.Parse(await Preview(Robot(), new { X = 12, Y = 23, Z = 31, W = 90 }));
        var frames = preview.RootElement.GetProperty("nodes").EnumerateArray()
            .ToDictionary(n => n.GetProperty("id").GetString()!);

        Assert.Equal("X", frames["Rails1"].GetProperty("address").GetString());
        Assert.Equal("Y", frames["Rails2"].GetProperty("address").GetString());
        Assert.Equal("Z", frames["Rails3"].GetProperty("address").GetString());
        Assert.Equal(JsonValueKind.Null, frames["Rails1"].GetProperty("parameterId").ValueKind);

        var xyz = frames["Part"].GetProperty("coordinatesMm");
        Assert.Equal(17, xyz[0].GetDouble(), 9);
        Assert.Equal(25, xyz[1].GetDouble(), 9);
        Assert.Equal(31, xyz[2].GetDouble(), 9);
    }

    [Fact]
    public async Task ExplicitLinkTakesPrecedenceOverTheCartesianRailAddress()
    {
        var robot = Robot();
        Rail(robot).Add(new XElement("ParameterName", new XAttribute("DefaultValue", "External")));
        using var preview = JsonDocument.Parse(await Preview(robot, new { U = 12 }));
        var commands = preview.RootElement.GetProperty("axisPositions");

        Assert.Equal(12, commands.GetProperty("U").GetDouble());
        Assert.Equal(0, commands.GetProperty("Y").GetDouble());
        Assert.Equal(0, commands.GetProperty("Z").GetDouble());
        Assert.False(commands.TryGetProperty("X", out _));
    }

    [Theory]
    [InlineData("unknown parameter", "unresolved axis")]
    [InlineData("nonstandard node", "unresolved axis")]
    [InlineData("nonstandard direction", "unresolved axis")]
    [InlineData("nonrobot machine", "unresolved axis")]
    [InlineData("duplicate address", "ambiguous address X")]
    [InlineData("native coupling", "native robot joint couplings")]
    public async Task PreviewRejectsUnresolvedOrAmbiguousRobotMotion(string change, string expected)
    {
        var robot = Robot();
        switch (change)
        {
            case "unknown parameter":
                Rail(robot).Add(new XElement("ParameterName", new XAttribute("DefaultValue", "Missing")));
                break;
            case "nonstandard node":
                Rail(robot).SetAttributeValue("ID", "UnknownRail");
                break;
            case "nonstandard direction":
                Rail(robot).Element("Direction")!.Element("X")!.SetAttributeValue("DefaultValue", "-1");
                break;
            case "nonrobot machine":
                robot.Root!.Element("SCType")!.Element("Group")!.SetAttributeValue("DefaultValue", "Milling");
                break;
            case "duplicate address":
                robot.Descendants("Address").Single(e => (string?)e.Attribute("DefaultValue") == "W")
                    .SetAttributeValue("DefaultValue", "X");
                break;
            case "native coupling":
                robot.Root!.Element("SCType")!.Add(new XElement("ControlData",
                    new XElement("IsConnected46Joints", new XAttribute("DefaultValue", "True"))));
                break;
        }

        var error = await Assert.ThrowsAsync<McpException>(() => Preview(robot));
        Assert.Contains(expected, error.Message);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1001)]
    public async Task UnboundRailUsesTheLinearConnectionLimits(int position)
    {
        var error = await Assert.ThrowsAsync<McpException>(() => Preview(Robot(), new { X = position }));

        Assert.Contains("outside [0, 1000]", error.Message);
    }

    private static XElement Rail(XDocument robot) => robot.Descendants("Schema").Single().Elements().Single();

    private static async Task<string> Preview(XDocument robot, object? positions = null)
    {
        var folder = Directory.CreateTempSubdirectory("mm-preview-robot-");
        try
        {
            string path = Path.Combine(folder.FullName, "robot.xml");
            robot.Save(path);
            var definition = JsonSerializer.SerializeToElement(new
            {
                template = new { path, sha256 = OsdTools.Hash(File.ReadAllBytes(path)) }
            });
            return await OsdTools.PreviewKinematicTemplate(definition, JsonSerializer.SerializeToElement(positions));
        }
        finally { folder.Delete(true); }
    }

    private static XDocument Robot() => XDocument.Parse("""
        <SCCollection>
          <SCType ID="Example" Type="AbstractMachine" Enabled="True">
            <GUID DefaultValue="{00000000-0000-0000-0000-000000000000}" />
            <Name DefaultValue="Example" />
            <Group DefaultValue="Robot" />
            <MachineStateParameters>
              <SCType ID="WristPosition" Type="TMachineStateParameter">
                <Address DefaultValue="W" />
              </SCType>
              <SCType ID="External" Type="TMachineStateParameter">
                <Address DefaultValue="U" />
              </SCType>
            </MachineStateParameters>
            <Schema>
              <SCType ID="Rails1" Type="TMachineAxis">
                <AxisType DefaultValue="Linear" />
                <Direction><X DefaultValue="1" /></Direction>
                <Matrix><SCType ID="Offset" Type="TTranslateX" DefaultValue="5" /></Matrix>
                <SCType ID="Rails2" Type="TMachineAxis">
                  <AxisType DefaultValue="Linear" />
                  <Direction><Y DefaultValue="1" /></Direction>
                  <SCType ID="Rails3" Type="TMachineAxis">
                    <AxisType DefaultValue="Linear" />
                    <Direction><Z DefaultValue="1" /></Direction>
                    <SCType ID="Wrist" Type="TMachineAxis">
                      <AxisType DefaultValue="Rotary" />
                      <ParameterName DefaultValue="WristPosition" />
                      <SCType ID="Part" Type="TWorkpieceHolderNode">
                        <Matrix><SCType ID="Offset" Type="TTranslateX" DefaultValue="2" /></Matrix>
                      </SCType>
                    </SCType>
                  </SCType>
                </SCType>
              </SCType>
            </Schema>
          </SCType>
        </SCCollection>
        """);
}
