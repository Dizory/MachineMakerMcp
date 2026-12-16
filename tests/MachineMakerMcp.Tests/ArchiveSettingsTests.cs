using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class ArchiveSettingsTests
{
    [Fact]
    public async Task WritesAssemblySettingsAndFloorIntoNewMma()
    {
        var definition = JsonSerializer.Deserialize<JsonElement>("""
            {"name":"Fixture","nodes":[{"id":"Base","kind":"base"}],
             "floorCS":{"origin":[12,-7,31],"rotation":[0,0,90],"toolActivated":true},
             "machineSettings":{
               "assembly":{"developer":"TestCell","priority":400},
               "arcs":{"xy":false,"yz":true,"maxRadiusMm":120,"middleOrientation":true},
               "interpolation":{"polar":true,"startFromC0":true},
               "tcpm":{"available":true,"defaultOn":true,"coordinateAxes":false},
               "origins":{"first":55,"prefix":"P"},
               "simulation":{"gougeToleranceMm":0.07,"resolution":"srLow","method":"smVoxel"},
               "coolants":[{"number":7,"supported":true,"name":"Water","switchTime":0.25}]
             }}
            """);
        using var output = JsonDocument.Parse(await OsdTools.CreateMmaProject(default, definition));
        string path = output.RootElement.GetProperty("path").GetString()!;
        using var zip = ZipFile.OpenRead(path);
        using var xml = zip.GetEntry("mechanismDescription_v2.xml")!.Open();
        XElement root = XElement.Load(xml);
        XNamespace assembly = root.Name.Namespace;
        XNamespace settings = "http://schemas.datacontract.org/2004/07/Assets.Scripts.Model.Assembly";
        XNamespace model = "http://schemas.datacontract.org/2004/07/Assets.Scripts.Model";
        XNamespace unity = "http://schemas.datacontract.org/2004/07/UnityEngine";
        var options = root.Element(assembly + "AssemblySettings")!;
        var names = options.Elements().Select(e => e.Name.LocalName).ToArray();
        Assert.All(options.Elements(), e => Assert.Equal(settings, e.Name.Namespace));
        Assert.Equal(names.Order(StringComparer.Ordinal), names);
        Assert.Equal("TestCell", (string?)options.Element(settings + "AssemblyDeveloper"));
        Assert.False((bool)options.Element(settings + "UseArcsInXYPlane")!);
        Assert.True((bool)options.Element(settings + "UseArcsInYZPlane")!);
        Assert.True((bool)options.Element(settings + "StartFromC0")!);
        Assert.True((bool)options.Element(settings + "TCPMDefaultState")!);
        Assert.False((bool)options.Element(settings + "IsTCPMCoordinateAxesCompensated")!);
        Assert.Equal(55, (int)options.Element(settings + "OPInitialNum")!);
        Assert.Equal("P", (string?)options.Element(settings + "OPPrefix"));
        Assert.Equal("srLow", (string?)options.Element(settings + "SimulationResolution"));
        var tolerance = options.Element(settings + "GougeDetectionTolerance")!;
        Assert.Equal(0.07, (double)tolerance.Element(settings + "Value")!);
        Assert.Equal("MilliMeter", (string?)tolerance.Element(settings + "m_Units"));
        var coolants = options.Element(settings + "Coolants")!.Elements(settings + "CoolantTube").ToArray();
        Assert.Equal(20, coolants.Length);
        Assert.Equal(7, (int)coolants[6].Element(settings + "Number")!);
        Assert.True((bool)coolants[6].Element(settings + "Supported")!);
        Assert.Equal("Water", (string?)coolants[6].Element(settings + "TubeName"));
        Assert.Equal(0.25, (double)coolants[6].Element(settings + "SwitchTime")!);

        var floor = root.Element(assembly + "FloorCS")!;
        var matrix = floor.Element(model + "Matrix")!;
        Assert.Equal(12, (double)matrix.Element(unity + "m03")!);
        Assert.Equal(-7, (double)matrix.Element(unity + "m13")!);
        Assert.Equal(31, (double)matrix.Element(unity + "m23")!);
        Assert.Equal(-1, (double)matrix.Element(unity + "m01")!, 10);
        Assert.Equal(1, (double)matrix.Element(unity + "m10")!, 10);
        Assert.True((bool)root.Element(assembly + "FloorCSToolActivated")!);
        var gizmo = root.Element(assembly + "GizmoDirections")!;
        Assert.Equal(-1, (double)gizmo.Element(settings + "FrontDirection")!.Element(unity + "x")!, 10);
        Assert.Equal(1, (double)gizmo.Element(settings + "RightDirection")!.Element(unity + "y")!, 10);

        string?[] unresolved = output.RootElement.GetProperty("schemeOnly").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(new[] { "machineSettings.assembly.priority", "machineSettings.arcs.middleOrientation",
            "machineSettings.simulation.method" }, unresolved);
    }
}
