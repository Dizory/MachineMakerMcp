using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveRobotSettingsContractTests
{
    [Fact]
    public async Task IndexedRobotCompensationWritesDerivedPositionerState()
    {
        var definition = JsonSerializer.SerializeToElement(new
        {
            name = "Synthetic robot",
            group = "Robot",
            nodes = new[] { new { id = "Base", kind = "base" } },
            assembly = new { parallelJoints23 = true, connectedJoints34 = false, connectedJoints46 = true, connectedJoints56 = true },
            machineSettings = new
            {
                indexed5Axis = new { toolTip = true, workpieceZero = true, coordinateAxes = false }
            }
        });
        using var report = JsonDocument.Parse(await OsdTools.CreateMmaProject(default, definition));
        using var archive = ZipFile.OpenRead(report.RootElement.GetProperty("path").GetString()!);
        using var input = archive.GetEntry("mechanismDescription_v2.xml")!.Open();
        var root = XElement.Load(input);
        var settings = root.Element(root.Name.Namespace + "AssemblySettings")!;
        XNamespace settingsNs = "http://schemas.datacontract.org/2004/07/Assets.Scripts.Model.Assembly";
        Assert.True((bool)settings.Element(settingsNs + "IsWorkpieceZeroCompensated")!);
        Assert.False((bool)settings.Element(settingsNs + "IsCoordinateAxesCompensated")!);
        Assert.False((bool)settings.Element(settingsNs + "SnapBaseToPositioner")!);
        Assert.True((bool)settings.Element(settingsNs + "IsFanucParallelJoints23")!);
        Assert.False((bool)settings.Element(settingsNs + "IsConnected34Joints")!);
        Assert.True((bool)settings.Element(settingsNs + "IsConnected46Joints")!);
        Assert.True((bool)settings.Element(settingsNs + "IsConnected56Joints")!);
        Assert.DoesNotContain(report.RootElement.GetProperty("schemeOnly").EnumerateArray(),
            item => item.GetString() == "assembly" || item.GetString()!.StartsWith("machineSettings", StringComparison.Ordinal));
    }
}
